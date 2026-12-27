// Selbstdiagnose: prüft die ganze Kette Energieplan -> PowerTray -> FanControl -> Plugin -> Sensoren und sagt, was zu tun ist.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace PowerTray
{
    enum Level { Ok, Info, Warn }

    class Check
    {
        public Level Level;
        public string Title, Text;
        public Check(Level l, string title, string text) { Level = l; Title = title; Text = text; }
    }

    static class Status
    {
        const string PluginFile = "FanControl.WattSensors.dll";

        public static bool PluginInstalled(FanControlClient fc) { return fc.Dir != null && File.Exists(Path.Combine(fc.Dir, "Plugins", PluginFile)); }

        public static List<Check> Run(TrayApp app)
        {
            var r = new List<Check>();
            Action<bool, string, string, string> add = (ok, title, good, bad) => r.Add(new Check(ok ? Level.Ok : Level.Warn, title, ok ? good : bad));

            // Profile und Energiepläne
            var plans = new HashSet<Guid>(Power.List().Select(p => p.Key));
            var lost = app.Profiles.Where(p => !plans.Contains(p.Plan)).Select(p => p.Name).ToArray();
            if (app.Profiles.Count == 0) r.Add(new Check(Level.Warn, L.T("Profile", "Profiles"), L.T("Noch keine Profile angelegt (Reiter Profile).", "No profiles yet (Profiles tab).")));
            else add(lost.Length == 0, L.T("Energiepläne", "Power plans"), app.Profiles.Count + L.T(" Profile, alle Energiepläne vorhanden", " profiles, all power plans exist"),
                L.T("Energieplan fehlt bei: ", "Power plan missing for: ") + string.Join(", ", lost));

            bool auto = Autostart.IsOn();
            r.Add(new Check(auto ? Level.Ok : Level.Info, "Autostart", auto ? L.T("PowerTray startet mit Windows", "PowerTray starts with Windows") : L.T("PowerTray startet nicht mit Windows (Reiter Allgemein)", "PowerTray does not start with Windows (General tab)")));

            // FanControl
            var fc = app.Fc;
            if (!fc.Installed)
            {
                r.Add(new Check(Level.Info, "FanControl", L.T("Nicht gefunden. PowerTray schaltet nur Energiepläne. Für Lüfterkurven von getfancontrol.com installieren.", "Not found. PowerTray only switches power plans. Install it from getfancontrol.com for fan curves.")));
                Sources(app, r);
                return r;
            }
            string ver = null;
            try { ver = FileVersionInfo.GetVersionInfo(fc.Exe).ProductVersion; } catch { }
            bool running = FanControlClient.IsRunning();
            add(running, "FanControl", "V" + System.Text.RegularExpressions.Regex.Replace((ver ?? "?").Split('+')[0], @"(\.0)+$", "") + L.T(" läuft", " is running"), L.T("Installiert, läuft aber nicht", "Installed but not running"));

            string fault = running ? LastFault(fc) : null;
            if (fault != null)
                r.Add(new Check(Level.Warn, L.T("FanControl-Sensoren", "FanControl sensors"), L.T("FanControl findet keine Sensoren: ", "FanControl finds no sensors: ") + fault +
                    (fault.IndexOf("computer sessions", StringComparison.OrdinalIgnoreCase) >= 0 ? L.T(" → Das WattSensors-Plugin ist zu alt für dieses FanControl. Plugin aktualisieren (install.ps1 -Component Plugin).", " → The WattSensors plugin is too old for this FanControl. Update it (install.ps1 -Component Plugin).") : "")));

            var missing = app.Profiles.Where(p => !string.IsNullOrEmpty(p.FanConfig) && fc.Resolve(p.FanConfig) == null).Select(p => p.FanConfig).Distinct().ToArray();
            if (app.Profiles.All(p => string.IsNullOrEmpty(p.FanConfig))) r.Add(new Check(Level.Info, L.T("Lüfterprofile", "Fan profiles"), L.T("Keinem Profil ist eine FanControl-Konfiguration zugeordnet", "No profile has a FanControl configuration assigned")));
            else add(missing.Length == 0, L.T("Lüfterprofile", "Fan profiles"), L.T("alle vorhanden, aktiv: ", "all present, active: ") + Path.GetFileNameWithoutExtension(fc.Current ?? "?"),
                L.T("In FanControl noch nicht gespeichert: ", "Not saved in FanControl yet: ") + string.Join(", ", missing));

            // Plugin und Sensoren
            bool plugin = PluginInstalled(fc);
            if (!plugin) r.Add(new Check(Level.Info, "WattSensors-Plugin", L.T("Nicht installiert. Ohne Plugin fehlen Watt-Kurven und die meisten Werte im Dashboard.", "Not installed. Without it there are no watt curves and few dashboard values.")));
            else add(app.Live.Fresh, "WattSensors-Plugin", app.Live.Sensors.Count + L.T(" Sensoren, aktuell", " sensors, up to date"),
                L.T("Installiert, liefert aber keine Daten. FanControl neu starten; hilft das nicht, Plugin aktualisieren.", "Installed but delivers no data. Restart FanControl; if that doesn't help, update the plugin."));

            foreach (string name in app.Profiles.Select(p => p.FanConfig).Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase))
                CheckConfig(app, name, r);
            Sources(app, r);
            return r;
        }

        static void Sources(TrayApp app, List<Check> r)
        {
            r.Add(new Check(app.CpuTemp.HasValue ? Level.Ok : Level.Info, L.T("CPU-Temperatur", "CPU temperature"), app.CpuTemp.HasValue ? app.CpuTemp.Value.ToString("0") + " °C" : L.T("Nicht verfügbar (kommt vom WattSensors-Plugin)", "Not available (comes from the WattSensors plugin)")));
            r.Add(new Check(app.CpuSource != null ? Level.Ok : Level.Info, L.T("CPU-Leistung", "CPU power"), app.CpuSource ?? L.T("Windows bietet auf diesem PC keinen Energiezähler an", "Windows has no energy meter on this PC")));
            r.Add(new Check(app.GpuSource != null ? Level.Ok : Level.Info, L.T("Grafikkarte", "Graphics card"), app.GpuSource ?? L.T("Keine AMD- oder NVIDIA-Karte mit Leistungssensor gefunden", "No AMD or NVIDIA card with a power sensor found")));
        }

        // Verweist ein Lüfterprofil auf Sensoren, die es nicht (mehr) gibt? Und verwässert ein Durchschnitt die Notfall-Kurve?
        static void CheckConfig(TrayApp app, string name, List<Check> r)
        {
            string path = app.Fc.Resolve(name);
            if (path == null) return;
            var cfg = new FanConfig();
            cfg.Load(path);
            string title = L.T("Kurven ", "Curves ") + Path.GetFileNameWithoutExtension(name);
            if (cfg.Controls.Count == 0) { r.Add(new Check(Level.Warn, title, L.T("Datei nicht lesbar oder leer", "File unreadable or empty"))); return; }
            if (app.Live.Fresh)
            {
                Func<string, bool> board = id => id != null && (id.StartsWith("/lpc/") || id.StartsWith("/intelcpu/") || id.StartsWith("/amdcpu/"));
                var gone = cfg.Curves.Values.Select(c => c.Source).Concat(cfg.Controls.Where(c => c.Enabled).Select(c => c.ControlId))
                    .Where(board).Distinct().Where(id => !app.Live.Get(id).HasValue).ToArray();
                if (gone.Length > 0) { r.Add(new Check(Level.Warn, title, L.T("Sensoren fehlen: ", "Missing sensors: ") + string.Join(", ", gone))); return; }
            }
            var weak = Diluted(cfg);
            if (weak.Count > 0)
                r.Add(new Check(Level.Info, title, L.T("Bei ", "For ") + string.Join(", ", weak.ToArray()) + L.T(" wird der Durchschnitt der Kurven genommen. Die Notfall-Kurve wirkt dadurch nur abgeschwächt; in FanControl \"Max\" wählen, wenn sie voll greifen soll.",
                    " the curves are averaged, which weakens the emergency curve. Choose \"Max\" in FanControl if it should act at full strength.")));
            else r.Add(new Check(Level.Ok, title, L.T("in Ordnung", "fine")));
        }

        /// <summary>Verwendete Mix-Kurven, die eine Notfall-Kurve nur im Durchschnitt berücksichtigen.</summary>
        public static List<string> Diluted(FanConfig cfg)
        {
            var used = new HashSet<string>(cfg.Controls.Where(c => c.Enabled && c.CurveName != null).Select(c => c.CurveName), StringComparer.OrdinalIgnoreCase);
            return cfg.Curves.Values.Where(c => c.IsMix && c.Mix == MixKind.Average && used.Contains(c.Name)
                && c.Children.Any(x => x != null && (x.IndexOf("Notfall", StringComparison.OrdinalIgnoreCase) >= 0 || x.IndexOf("Emergency", StringComparison.OrdinalIgnoreCase) >= 0)))
                .Select(c => c.Name).ToList();
        }

        static string LastFault(FanControlClient fc)
        {
            try
            {
                string log = Path.Combine(fc.Dir, "log.txt");
                foreach (var p in Process.GetProcessesByName("FanControl"))
                    using (p) if (File.GetLastWriteTime(log) < p.StartTime) return null;   // Fehler stammt von einem früheren Lauf
                return LastFault(Files.ReadShared(log));
            }
            catch { return null; }
        }

        /// <summary>Letzter Sensorfehler im FanControl-Protokoll, sofern danach kein sauberer Start mehr kam.</summary>
        public static string LastFault(string log)
        {
            string fault = null;
            foreach (string l in log.Split('\n'))
            {
                int i = l.IndexOf(": Open - ", StringComparison.Ordinal);
                if (i >= 0) fault = l.Substring(i + 9).Trim();
                else if (l.Contains("LiveBridge: ok")) fault = null;   // alte Plugins melden das VOR dem Fehler, neue erst nach dem Öffnen
            }
            return fault;
        }

        public static string AsText(IEnumerable<Check> checks)
        {
            var sb = new StringBuilder("PowerTray " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3) + " · " + Environment.OSVersion.VersionString + "\r\n");
            sb.AppendLine(string.Join(" · ", new[] { HardwareInfo.Cpu, HardwareInfo.Gpu, HardwareInfo.Board }.Where(x => x.Length > 0).ToArray()));
            foreach (var c in checks) sb.AppendLine((c.Level == Level.Ok ? "[ok]   " : c.Level == Level.Info ? "[info] " : "[!]    ") + c.Title + ": " + c.Text);
            return sb.ToString();
        }
    }
}
