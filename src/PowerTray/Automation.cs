// Automatik: wählt das Profil nach Zustand. Reihenfolge = Priorität, die erste zutreffende Regel gewinnt:
//   1. Spiel     - Steam meldet ein laufendes Spiel, eine Exe aus SpielExe läuft oder ein Spiel belegt den Bildschirm exklusiv
//   2. Leerlauf  - keine Maus-/Tastatureingabe seit IdleMinuten
//   3. Desktop   - alles andere
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PowerTray
{
    enum AutoState { Game = 0, Idle = 1, Desktop = 2 }

    /// <summary>Ein Messpunkt (alle 2 s) fürs Dashboard.</summary>
    class Sample
    {
        public DateTime T;
        public float? Cpu, Gpu, Load, CpuTemp, GpuTemp;
        public int Profile;
        public Dictionary<string, float?> Fan = new Dictionary<string, float?>();
        public Dictionary<string, float?> Demand = new Dictionary<string, float?>();   // "Gruppe/Kurve" -> %
        public Dictionary<string, float?> Temps = new Dictionary<string, float?>();    // TempRow.Key -> °C
    }

    class AutoSettings
    {
        public bool Enabled = true;
        public int IdleMinutes = 10;
        public int GameProfile, IdleProfile, DesktopProfile;              // Position in der Profilliste ab 1, 0 = keins
        public string[] GameExes = new string[0];
        public HashSet<int> SteamIgnore = new HashSet<int> { 431960 };    // Wallpaper Engine läuft dauerhaft über Steam
    }

    /// <summary>Welcher Ordner in steamapps\common gehört zu welcher AppID? Aus den appmanifest_*.acf der Bibliothek.</summary>
    static class SteamLibrary
    {
        const string Common = @"\steamapps\common\";

        /// <summary>Teilt "D:\Steam\steamapps\common\Spiel\bin\x.exe" in Bibliothek (…\steamapps) und Spielordner.</summary>
        public static bool Split(string path, out string steamapps, out string folder)
        {
            steamapps = folder = null;
            int i = path == null ? -1 : path.IndexOf(Common, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return false;
            steamapps = path.Substring(0, i + Common.Length - "common\\".Length - 1);
            folder = path.Substring(i + Common.Length).Split('\\')[0];
            return folder.Length > 0;
        }

        public static Dictionary<string, int> Read(string steamapps)
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (string f in Directory.GetFiles(steamapps, "appmanifest_*.acf"))
                {
                    string s = Files.ReadShared(f);
                    var id = Regex.Match(s, "\"appid\"\\s+\"(\\d+)\"", RegexOptions.IgnoreCase);
                    var dir = Regex.Match(s, "\"installdir\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
                    if (id.Success && dir.Success) d[dir.Groups[1].Value] = int.Parse(id.Groups[1].Value);
                }
            }
            catch (Exception ex) { Log.Error("Steam-Bibliothek", ex); }
            return d;
        }
    }

    class Automation
    {
        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;

        public AutoSettings S = new AutoSettings();
        public AutoState State = AutoState.Desktop;
        public TimeSpan Idle;
        public string Game;            // Name des erkannten Spiels oder null
        public bool ManualOverride;    // Nutzer hat manuell gewählt -> gilt bis zum nächsten Zustandswechsel
        bool hasState;
        int steamId;                   // laufende Steam-App, 0 = keine

        /// <summary>Beim nächsten Evaluate neu entscheiden (Einstellungen geändert, Automatik eingeschaltet).</summary>
        public void Reset() { hasState = false; ManualOverride = false; }

        static TimeSpan IdleTime()
        {
            var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
            if (!GetLastInputInfo(ref li)) return TimeSpan.Zero;
            return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - li.dwTime));
        }

        static bool ProcessExists(string name)
        {
            var ps = Process.GetProcessesByName(name);
            foreach (var p in ps) p.Dispose();
            return ps.Length > 0;
        }

        string SteamGame()
        {
            steamId = 0;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    if (k == null) return null;
                    int id = Convert.ToInt32(k.GetValue("RunningAppID", 0));
                    if (id <= 0 || S.SteamIgnore.Contains(id)) return null;
                    if (!ProcessExists("steam")) return null;   // nach einem Steam-Absturz bleibt die ID sonst ewig stehen
                    steamId = id;
                    using (var a = k.OpenSubKey(@"Apps\" + id))
                    {
                        string n = a != null ? a.GetValue("Name") as string : null;
                        return string.IsNullOrEmpty(n) ? "Steam-App " + id : n;
                    }
                }
            }
            catch (Exception ex) { Log.Error("Steam", ex); return null; }
        }

        IEnumerable<string> GameNames() { return S.GameExes.Select(e => Path.GetFileNameWithoutExtension(e)).Where(n => !string.IsNullOrEmpty(n)); }

        static bool FullscreenGame() { int s; return SHQueryUserNotificationState(out s) == 0 && s == QUNS_RUNNING_D3D_FULL_SCREEN; }

        public static string ImagePath(int pid)
        {
            IntPtr h = OpenProcess(0x1000 /*QUERY_LIMITED_INFORMATION*/, false, pid);
            if (h == IntPtr.Zero) return null;
            try { var sb = new StringBuilder(1024); int n = sb.Capacity; return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null; }
            finally { CloseHandle(h); }
        }

        /// <summary>Gehört dieser Steam-Ordner zum laufenden Spiel? Dauerläufer wie Wallpaper Engine (SteamIgnorieren) nie.</summary>
        public static bool IsGameFolder(string folder, Dictionary<string, int> library, int runningId, ICollection<int> ignore)
        {
            int id;
            if (!library.TryGetValue(folder, out id)) return runningId == 0;
            return !ignore.Contains(id) && (runningId == 0 || id == runningId);
        }

        /// <summary>Prozesse des laufenden Spiels. Der Aufrufer gibt sie frei.</summary>
        public List<Process> GameProcesses()
        {
            var list = new List<Process>();
            var exes = new HashSet<string>(GameNames(), StringComparer.OrdinalIgnoreCase);
            var libs = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            {
                bool hit = exes.Contains(p.ProcessName);
                string apps, folder;
                if (!hit && SteamLibrary.Split(ImagePath(p.Id), out apps, out folder))
                {
                    Dictionary<string, int> lib;
                    if (!libs.TryGetValue(apps, out lib)) libs[apps] = lib = SteamLibrary.Read(apps);
                    hit = IsGameFolder(folder, lib, steamId, S.SteamIgnore);
                }
                if (hit) list.Add(p); else p.Dispose();
            }
            return list;
        }

        /// <summary>Bewertet die Regeln. Gibt true zurück, wenn sich der Zustand geändert hat.</summary>
        public bool Evaluate(out string reason)
        {
            Idle = IdleTime();
            Game = SteamGame() ?? GameNames().FirstOrDefault(ProcessExists) ?? (FullscreenGame() ? L.T("Vollbild-Spiel", "Fullscreen game") : null);

            AutoState next;
            if (Game != null) { next = AutoState.Game; reason = L.T("Spiel läuft: ", "Game running: ") + Game; }
            else if (Idle.TotalMinutes >= S.IdleMinutes) { next = AutoState.Idle; reason = L.T("Keine Eingabe seit ", "No input for ") + S.IdleMinutes + " min"; }
            else { next = AutoState.Desktop; reason = L.T("Desktop, kein Spiel", "Desktop, no game"); }

            bool changed = !hasState || next != State;
            hasState = true;
            State = next;
            if (changed) ManualOverride = false;
            return changed;
        }

        /// <summary>Index in der Profilliste oder -1.</summary>
        public int ProfileFor(AutoState s)
        {
            return (s == AutoState.Game ? S.GameProfile : s == AutoState.Idle ? S.IdleProfile : S.DesktopProfile) - 1;
        }

        public static string StateName(AutoState s)
        {
            return s == AutoState.Game ? L.T("SPIEL", "GAME") : s == AutoState.Idle ? L.T("LEERLAUF", "IDLE") : "DESKTOP";
        }
    }
}
