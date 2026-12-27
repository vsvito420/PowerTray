// PowerTray.ini: lesen, ändern (Kommentare bleiben erhalten) und in typisierte Einstellungen übersetzen.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PowerTray
{
    class Profile
    {
        public string Name;
        public Guid Plan;
        public string FanConfig;
        public Color Color;
    }

    class IniFile
    {
        readonly List<string> lines;

        IniFile(IEnumerable<string> l) { lines = l.ToList(); }

        public static IniFile Parse(string text) { return new IniFile(text.Replace("\r\n", "\n").Split('\n')); }

        public static IniFile Load(string path) { return Parse(Files.ReadShared(path)); }

        /// <summary>Erst in eine Nebendatei schreiben, dann tauschen - ein Absturz hinterlässt nie eine halbe INI.</summary>
        public void Save(string path)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, ToString(), new UTF8Encoding(true));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }

        public override string ToString() { return string.Join("\r\n", lines.ToArray()).TrimEnd() + "\r\n"; }

        static bool IsHeader(string l) { l = l.Trim(); return l.StartsWith("[") && l.EndsWith("]"); }
        static bool IsComment(string l) { l = l.Trim(); return l.Length == 0 || l.StartsWith(";") || l.StartsWith("#"); }

        static bool Split(string line, out string key, out string value)
        {
            key = value = null;
            int eq = line.IndexOf('=');
            if (eq <= 0 || IsComment(line) || IsHeader(line)) return false;
            key = line.Substring(0, eq).Trim();
            value = Regex.Replace(line.Substring(eq + 1), @"\s;.*$", "").Trim();   // "Wert   ; Kommentar"
            return true;
        }

        int Find(string section) { return lines.FindIndex(l => IsHeader(l) && l.Trim().Trim('[', ']').Trim().Equals(section, StringComparison.OrdinalIgnoreCase)); }

        int End(int header)
        {
            int i = header + 1;
            while (i < lines.Count && !IsHeader(lines[i])) i++;
            return i;
        }

        /// <summary>Alle Schlüssel eines Abschnitts oder null, wenn es ihn nicht gibt.</summary>
        public Dictionary<string, string> Section(string name)
        {
            int s = Find(name);
            if (s < 0) return null;
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = s + 1; i < End(s); i++) { string k, v; if (Split(lines[i], out k, out v)) d[k] = v; }
            return d;
        }

        public string Get(string section, string key, string def)
        {
            var d = Section(section);
            string v;
            return d != null && d.TryGetValue(key, out v) && v.Length > 0 ? v : def;
        }

        public void Set(string section, string key, string value)
        {
            int s = Find(section);
            if (s < 0) { if (lines.Count > 0 && lines[lines.Count - 1].Trim().Length > 0) lines.Add(""); lines.Add("[" + section + "]"); s = lines.Count - 1; }
            int insert = s + 1;
            for (int i = s + 1; i < End(s); i++)
            {
                string k, v;
                if (!Split(lines[i], out k, out v)) continue;
                insert = i + 1;
                if (k.Equals(key, StringComparison.OrdinalIgnoreCase)) { if (v != value) lines[i] = key + "=" + value; return; }
            }
            lines.Insert(insert, key + "=" + value);
        }

        public void Remove(string section, string key)
        {
            int s = Find(section);
            if (s < 0) return;
            for (int i = End(s) - 1; i > s; i--)
            {
                string k, v;
                if (Split(lines[i], out k, out v) && k.Equals(key, StringComparison.OrdinalIgnoreCase)) lines.RemoveAt(i);
            }
        }

        /// <summary>Entfernt einen Abschnitt. Kommentare direkt vor dem nächsten Abschnitt gehören zu diesem und bleiben stehen.</summary>
        public void RemoveSection(string section)
        {
            int s = Find(section);
            if (s < 0) return;
            int e = End(s);
            while (e > s + 1 && IsComment(lines[e - 1])) e--;
            lines.RemoveRange(s, e - s);
        }
    }

    class Settings
    {
        public const int MaxProfiles = 9;

        public string FanControlExe = "", FanConfigFolder = "";
        public bool Watchdog = true, DashboardOnStart;
        public AutoSettings Auto = new AutoSettings();
        public List<Profile> Profiles = new List<Profile>();
        public Dictionary<string, string> Case, Sensors;
        public Rectangle DashboardBounds;
        public bool DashboardMaximized;
        public int BenchSeconds = 180;
        public float LimitCpu = 95, LimitGpu = 105, LimitVrm = 105;

        public static Settings From(IniFile ini)
        {
            var s = new Settings
            {
                FanControlExe = ini.Get("Allgemein", "FanControlExe", ""),
                FanConfigFolder = ini.Get("Allgemein", "FanConfigFolder", ""),
                Watchdog = ini.Get("Allgemein", "FanControlWaechter", "1") != "0",
                DashboardOnStart = ini.Get("Allgemein", "DashboardBeimStart", "0") == "1",
                Case = ini.Section("Gehaeuse"),
                Sensors = ini.Section("Sensoren"),
                BenchSeconds = Math.Max(30, Int(ini.Get("Benchmark", "LastSekunden", ""), 180)),
                LimitCpu = Num(ini.Get("Benchmark", "GrenzeCpu", ""), 95),
                LimitGpu = Num(ini.Get("Benchmark", "GrenzeGpuHotspot", ""), 105),
                LimitVrm = Num(ini.Get("Benchmark", "GrenzeVrm", ""), 105)
            };

            // Fehlt ein [ProfilN] oder ist es ungültig, darf die Automatik nicht auf das falsche Profil rutschen:
            // Nummer aus der INI -> Position in der Liste.
            var position = new Dictionary<int, int>();
            for (int i = 1; i <= MaxProfiles; i++)
            {
                string sec = "Profil" + i;
                Guid plan;
                if (!Guid.TryParse(ini.Get(sec, "Plan", ""), out plan)) continue;
                Color c;
                try { c = ColorTranslator.FromHtml(ini.Get(sec, "Farbe", "#4A90E2")); } catch { c = Color.SteelBlue; }
                s.Profiles.Add(new Profile { Name = ini.Get(sec, "Name", L.T("Profil ", "Profile ") + i), Plan = plan, FanConfig = ini.Get(sec, "FanConfig", ""), Color = c });
                position[i] = s.Profiles.Count;
            }
            Func<string, int, int> prof = (key, def) => { int p; return position.TryGetValue(Int(ini.Get("Automatik", key, ""), def), out p) ? p : 0; };
            s.Auto = new AutoSettings
            {
                Enabled = ini.Get("Automatik", "Aktiv", "1") != "0",
                IdleMinutes = Math.Max(1, Int(ini.Get("Automatik", "IdleMinuten", ""), 10)),
                GameProfile = prof("ProfilSpiel", 3), IdleProfile = prof("ProfilIdle", 1), DesktopProfile = prof("ProfilDesktop", 2),
                GameExes = List(ini.Get("Automatik", "SpielExe", "")),
                SteamIgnore = new HashSet<int>(List(ini.Get("Automatik", "SteamIgnorieren", "431960").Replace(' ', ',')).Select(x => Int(x, 0)).Where(x => x > 0))
            };

            string[] pos = ini.Get("Dashboard", "Position", "").Split(',');
            if (pos.Length >= 4)
            {
                s.DashboardBounds = new Rectangle(Int(pos[0], 0), Int(pos[1], 0), Int(pos[2], 0), Int(pos[3], 0));
                s.DashboardMaximized = pos.Length > 4 && pos[4].Trim() == "1";
            }
            return s;
        }

        static string[] List(string v) { return v.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray(); }
        static int Int(string v, int def) { int n; return int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) ? n : def; }
        static float Num(string v, float def) { float n; return float.TryParse(v.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? n : def; }

        public static string Html(Color c) { return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2"); }

        /// <summary>Profile und Automatik zurückschreiben (Reihenfolge = Nummer). Überzählige Abschnitte verschwinden.</summary>
        public static void WriteProfiles(IniFile ini, List<Profile> profiles)
        {
            for (int i = 1; i <= MaxProfiles; i++)
            {
                string sec = "Profil" + i;
                if (i > profiles.Count) { ini.RemoveSection(sec); continue; }
                var p = profiles[i - 1];
                ini.Set(sec, "Name", p.Name);
                ini.Set(sec, "Plan", p.Plan.ToString());
                ini.Set(sec, "FanConfig", p.FanConfig ?? "");
                ini.Set(sec, "Farbe", Html(p.Color));
            }
        }

        // Erster Start: Profile aus den vorhandenen Windows-Energieplänen ableiten.
        public static string DefaultIni(List<KeyValuePair<Guid, string>> plans)
        {
            var known = new[]
            {
                new Profile { Plan = new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), Name = L.T("Leise", "Quiet"), FanConfig = "Leise.json", Color = ColorTranslator.FromHtml("#3CB371") },
                new Profile { Plan = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), Name = L.T("Ausgewogen", "Balanced"), FanConfig = "Ausgewogen.json", Color = ColorTranslator.FromHtml("#4A90E2") },
                new Profile { Plan = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), Name = L.T("Leistung", "Performance"), FanConfig = "Leistung.json", Color = ColorTranslator.FromHtml("#F5A623") },
                new Profile { Plan = new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61"), Name = "Turbo", FanConfig = "Turbo.json", Color = ColorTranslator.FromHtml("#E5533D") },
            };
            var profiles = known.Where(k => plans.Any(p => p.Key == k.Plan)).ToList();
            if (profiles.Count < 2)   // z. B. Modern Standby / Herstellerpläne: alle vorhandenen Pläne übernehmen
                profiles = plans.Take(MaxProfiles).Select((p, i) => new Profile { Name = p.Value, Plan = p.Key, FanConfig = "", Color = known[Math.Min(i, 3)].Color }).ToList();
            int n = Math.Max(1, profiles.Count);

            var sb = new StringBuilder();
            Action<string, string> line = (de, en) => sb.AppendLine(L.T(de, en));
            line("; PowerTray - am einfachsten über das Tray-Menü -> Einstellungen ändern.", "; PowerTray - easiest to change via tray menu -> Settings.");
            line("; Profile von leise (oben) nach Leistung (unten). Mausrad hoch = nächstes Profil.", "; Profiles from quiet (top) to performance (bottom). Mouse wheel up = next profile.");
            line("; Plan = GUID aus 'powercfg /list'. FanConfig = in FanControl gespeicherte Konfiguration (leer = Lüfter nicht umschalten).",
                 "; Plan = GUID from 'powercfg /list'. FanConfig = configuration saved in FanControl (empty = don't switch fans).");
            sb.AppendLine().AppendLine("[Allgemein]");
            line("; Leer = automatisch suchen, FanControlExe=aus = FanControl nicht benutzen", "; Empty = auto-detect, FanControlExe=off = don't use FanControl");
            sb.AppendLine("FanControlExe=").AppendLine("FanConfigFolder=");
            line("; 1 = FanControl neu starten, falls es beendet wird", "; 1 = restart FanControl if it exits");
            sb.AppendLine("FanControlWaechter=1").AppendLine();
            line("; Automatik: Spiel > Leerlauf > Desktop. Werte = Nummer aus [ProfilN].", "; Automation: game > idle > desktop. Values = number from [ProfilN].");
            sb.AppendLine("[Automatik]").AppendLine("Aktiv=1").AppendLine("IdleMinuten=10")
              .AppendLine("ProfilSpiel=" + Math.Min(3, n)).AppendLine("ProfilIdle=1").AppendLine("ProfilDesktop=" + Math.Min(2, n));
            line("; Zusätzliche Spiele außerhalb von Steam (Exe-Namen, Komma-getrennt)", "; Extra non-Steam games (exe names, comma-separated)");
            sb.AppendLine("SpielExe=");
            line("; Steam-AppIDs, die nicht als Spiel zählen (431960 = Wallpaper Engine)", "; Steam AppIDs that don't count as games (431960 = Wallpaper Engine)");
            sb.AppendLine("SteamIgnorieren=431960");
            var ini = IniFile.Parse(sb.ToString());
            WriteProfiles(ini, profiles);
            return ini.ToString();
        }
    }
}
