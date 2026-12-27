// Alles, was mit dem Programm FanControl zu tun hat: finden, starten, Konfiguration umschalten und prüfen, ob es sie übernommen hat.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace PowerTray
{
    class FanControlClient
    {
        public delegate void NotifyFn(string title, string text, ToolTipIcon icon);

        const int ConfirmSeconds = 15;     // so lange darf FanControl brauchen, bis die neue Konfiguration aktiv ist
        const int RestartPauseSeconds = 60;

        readonly NotifyFn notify;
        readonly HashSet<string> missingReported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public string Exe = "";
        public string ConfigFolder = "";
        /// <summary>Aktive Konfiguration (Dateiname) - auch wenn sie direkt in FanControl umgestellt wurde.</summary>
        public string Current;

        string pending;                    // gesetzt, aber von FanControl noch nicht bestätigt
        DateTime pendingSince;
        bool retried;
        DateTime lastStart = DateTime.MinValue, cacheStamp;
        string cacheActive;
        int misses;

        public FanControlClient(NotifyFn notify) { this.notify = notify; }

        public bool Installed { get { return File.Exists(Exe); } }
        public string Dir { get { return string.IsNullOrEmpty(Exe) ? null : Path.GetDirectoryName(Exe); } }

        public void Configure(string exe, string folder)
        {
            Exe = Off(exe) ? "" : File.Exists(exe) ? exe : Locate() ?? "";
            ConfigFolder = folder ?? "";
            cacheStamp = DateTime.MinValue;
            missingReported.Clear();
        }

        /// <summary>"aus" statt eines Pfads: FanControl ist zwar da, soll aber in Ruhe gelassen werden.</summary>
        static bool Off(string exe) { exe = (exe ?? "").Trim(); return exe.Equals("aus", StringComparison.OrdinalIgnoreCase) || exe.Equals("off", StringComparison.OrdinalIgnoreCase); }

        /// <summary>Oberfläche oder der Dienst (FanControl.Service) läuft.</summary>
        public static bool IsRunning() { return Count("FanControl") + Count("FanControl.Service") > 0; }

        static int Count(string name)
        {
            var ps = Process.GetProcessesByName(name);
            foreach (var p in ps) p.Dispose();
            return ps.Length;
        }

        // Installer, winget, Scoop, laufender Prozess (portable Version).
        static string Locate()
        {
            var c = new List<string>();
            foreach (var p in Process.GetProcessesByName("FanControl"))
                using (p) { string path = Automation.ImagePath(p.Id); if (path != null) c.Add(path); }
            foreach (var f in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
                c.Add(Path.Combine(Environment.GetFolderPath(f), "FanControl", "FanControl.exe"));
            c.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "FanControl", "FanControl.exe"));
            c.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "apps", "fancontrol", "current", "FanControl.exe"));
            return c.FirstOrDefault(File.Exists);
        }

        // ---------- Konfigurationen ----------

        public List<string> Folders()
        {
            var dirs = new List<string>();
            if (!string.IsNullOrEmpty(ConfigFolder)) dirs.Add(ConfigFolder);
            if (Dir != null) dirs.Add(Path.Combine(Dir, "Configurations"));
            foreach (var f in new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData })
                dirs.Add(Path.Combine(Environment.GetFolderPath(f), "FanControl", "Configurations"));
            return dirs.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public List<string> Configs()
        {
            return Folders().SelectMany(d => { try { return Directory.GetFiles(d, "*.json"); } catch { return new string[0]; } })
                .Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Voller Pfad einer Konfiguration oder null.</summary>
        public string Resolve(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
            return Folders().Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
        }

        // ---------- Umschalten ----------

        public bool Apply(string name)
        {
            if (string.IsNullOrEmpty(name) || !Installed) return false;   // Profil ohne Lüfter bzw. PC ohne FanControl: nur Energieplan
            if (Resolve(name) == null)
            {
                Log.Write("Lüfterprofil fehlt: " + name);
                if (missingReported.Add(name))
                    notify(L.T("Lüfterprofil fehlt", "Fan profile missing"), "\"" + name + "\" " + L.T("gibt es in FanControl noch nicht. Dort speichern oder in den Einstellungen ein anderes wählen.", "does not exist in FanControl yet. Save it there or pick another one in the settings."), ToolTipIcon.Warning);
                return false;
            }
            if (!Launch(name)) return false;
            Current = name; pending = name; pendingSince = DateTime.Now; retried = false;
            return true;
        }

        // FanControl reicht "-c" an die laufende Instanz weiter; läuft keine, startet es minimiert mit dieser Konfiguration.
        bool Launch(string config)
        {
            bool running = Count("FanControl") > 0;
            string args = ((string.IsNullOrEmpty(config) ? "" : "-c \"" + config + "\"") + (running ? "" : " -m")).Trim();
            if (!running) { lastStart = DateTime.Now; misses = 0; }
            try
            {
                try { Start(args, false); }
                catch (Win32Exception ex) { if (ex.NativeErrorCode != 740) throw; Start(args, true); }   // 740 = braucht Adminrechte -> Windows fragen lassen
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("FanControl starten", ex);
                notify(L.T("FanControl startet nicht", "FanControl won't start"), ex.Message, ToolTipIcon.Error);
                return false;
            }
        }

        void Start(string args, bool shell)
        {
            using (Process.Start(new ProcessStartInfo(Exe, args) { UseShellExecute = shell, WorkingDirectory = Dir })) { }
        }

        public void OpenWindow() { if (Installed) try { Start("", true); } catch (Exception ex) { Log.Error("FanControl öffnen", ex); } }

        /// <summary>Welche Konfiguration FanControl laut eigener CACHE-Datei benutzt (null = unbekannt).</summary>
        string ReadActive()
        {
            if (Dir == null) return null;
            try
            {
                string f = Path.Combine(Dir, "Configurations", "CACHE");
                if (!File.Exists(f)) return null;
                DateTime t = File.GetLastWriteTimeUtc(f);
                if (t != cacheStamp)
                {
                    var m = Regex.Match(Files.ReadShared(f), "\"CurrentConfigFileName\"\\s*:\\s*\"([^\"]+)\"");
                    if (!m.Success) return cacheActive;   // wird gerade geschrieben -> beim nächsten Takt nochmal
                    cacheActive = m.Groups[1].Value; cacheStamp = t;
                }
                return cacheActive;
            }
            catch { return cacheActive; }
        }

        public static bool Same(string a, string b)
        {
            return string.Equals(Path.GetFileName(a ?? ""), Path.GetFileName(b ?? ""), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Im 2-s-Takt: hat FanControl die gewünschte Konfiguration übernommen (sonst einmal wiederholen), oder wurde sie dort
        /// von Hand gewechselt? True, wenn sich <see cref="Current"/> geändert hat.
        /// </summary>
        public bool Sync()
        {
            string active = ReadActive();
            if (active == null) return false;
            if (pending != null)
            {
                if (Same(active, pending)) { pending = null; return false; }
                if ((DateTime.Now - pendingSince).TotalSeconds < ConfirmSeconds || !IsRunning()) return false;
                if (!retried)
                {
                    Log.Write("FanControl hat " + pending + " nicht übernommen (aktiv: " + active + ") - zweiter Versuch");
                    retried = true; pendingSince = DateTime.Now;
                    Launch(pending);
                    return false;
                }
                Log.Write("FanControl übernimmt " + pending + " nicht");
                notify(L.T("Lüfterprofil nicht übernommen", "Fan profile not applied"), L.T("FanControl reagiert nicht auf den Wechsel zu ", "FanControl does not react to switching to ") + Path.GetFileNameWithoutExtension(pending) + ".", ToolTipIcon.Warning);
                pending = null;
            }
            if (Same(active, Current)) return false;
            Current = active;
            return true;
        }

        /// <summary>FanControl muss laufen, sonst bleiben z. B. GPU-Lüfter auf dem letzten Wert hängen.</summary>
        public void Watchdog(string fallbackConfig)
        {
            if (!Installed) return;
            if (IsRunning()) { misses = 0; return; }
            if (++misses < 3) return;                                                      // ~6 s Gnadenfrist (Update, Neustart)
            if ((DateTime.Now - lastStart).TotalSeconds < RestartPauseSeconds) return;     // nicht im Kreis neu starten
            string cfg = !string.IsNullOrEmpty(Current) ? Current : fallbackConfig;
            Log.Write("Wächter: FanControl läuft nicht, starte es mit " + cfg);
            if (!Launch(cfg)) return;
            notify(L.T("FanControl neu gestartet", "FanControl restarted"), L.T("FanControl lief nicht mehr und wurde automatisch neu gestartet.", "FanControl had stopped and was restarted automatically."), ToolTipIcon.Warning);
        }
    }
}
