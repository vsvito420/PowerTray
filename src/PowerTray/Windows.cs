// Kleine Bausteine rund um Windows: Sprache, Dateien, Protokoll, Energiepläne, Mausrad-Hook.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PowerTray
{
    static class L
    {
        public static readonly bool De = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
        public static string T(string de, string en) { return De ? de : en; }
    }

    static class Files
    {
        /// <summary>Gemeinsamer Datenordner mit dem FanControl-Plugin (live.json), dazu Protokoll und Benchmark.</summary>
        public static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PowerTray");

        /// <summary>Liest, ohne andere Programme beim Schreiben zu blockieren (FanControl speichert seine Dateien jederzeit).</summary>
        public static string ReadShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, Encoding.UTF8)) return r.ReadToEnd();
        }
    }

    /// <summary>Protokoll in %ProgramData%\PowerTray\powertray.log. Schreibt nie eine Ausnahme nach außen.</summary>
    static class Log
    {
        public static readonly string FilePath = Path.Combine(Files.DataDir, "powertray.log");
        const long MaxBytes = 512 * 1024;
        static readonly object gate = new object();
        static string lastError;
        static DateTime lastErrorAt;

        public static bool Enabled = true;   // Tests schreiben nicht ins echte Protokoll

        public static void Write(string msg)
        {
            if (!Enabled) return;
            lock (gate)
                try
                {
                    Directory.CreateDirectory(Files.DataDir);
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > MaxBytes) { File.Delete(FilePath + ".old"); File.Move(FilePath, FilePath + ".old"); }
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\r\n", new UTF8Encoding(false));
                }
                catch { }
        }

        /// <summary>Gleiche Fehler (z. B. aus dem 2-s-Takt) höchstens alle 10 Minuten.</summary>
        public static void Error(string where, Exception ex)
        {
            string key = where + ex.GetType().Name + ex.Message;
            lock (gate)
            {
                if (key == lastError && (DateTime.Now - lastErrorAt).TotalMinutes < 10) return;
                lastError = key; lastErrorAt = DateTime.Now;
            }
            Write("FEHLER " + where + ": " + ex);
        }
    }

    static class Native
    {
        [DllImport("powrprof.dll")] public static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr guid);
        [DllImport("powrprof.dll")] public static extern uint PowerSetActiveScheme(IntPtr root, ref Guid guid);
        [DllImport("powrprof.dll")] public static extern uint PowerEnumerate(IntPtr root, IntPtr scheme, IntPtr sub, uint flags, uint index, byte[] buffer, ref uint size);
        [DllImport("powrprof.dll")] public static extern uint PowerReadFriendlyName(IntPtr root, ref Guid scheme, IntPtr sub, IntPtr setting, byte[] buffer, ref uint size);
        [DllImport("kernel32.dll")] public static extern IntPtr LocalFree(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hWnd);

        [StructLayout(LayoutKind.Sequential)]
        public struct NOTIFYICONIDENTIFIER { public uint cbSize; public IntPtr hWnd; public uint uID; public Guid guidItem; }
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int left, top, right, bottom; }
        [DllImport("shell32.dll")] public static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER id, out RECT rect);

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT { public int x, y; public int mouseData; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr hMod, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int n, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern int GetMessage(out MSG m, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    }

    static class Power
    {
        const uint ACCESS_SCHEME = 16;

        public static Guid Active()
        {
            IntPtr p;
            if (Native.PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return Guid.Empty;
            Guid g = (Guid)Marshal.PtrToStructure(p, typeof(Guid));
            Native.LocalFree(p);
            return g;
        }

        public static bool SetActive(Guid g) { return Native.PowerSetActiveScheme(IntPtr.Zero, ref g) == 0; }

        public static string Name(Guid g)
        {
            uint size = 0;
            Native.PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, null, ref size);
            if (size == 0) return g.ToString();
            byte[] buf = new byte[size];
            if (Native.PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, buf, ref size) != 0) return g.ToString();
            return Encoding.Unicode.GetString(buf).TrimEnd('\0');
        }

        public static List<KeyValuePair<Guid, string>> List()
        {
            var list = new List<KeyValuePair<Guid, string>>();
            for (uint i = 0; i < 64; i++)
            {
                byte[] buf = new byte[16];
                uint size = 16;
                if (Native.PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, i, buf, ref size) != 0) break;
                Guid g = new Guid(buf);
                list.Add(new KeyValuePair<Guid, string>(g, Name(g)));
            }
            return list;
        }
    }

    /// <summary>
    /// Mausrad über dem Tray-Icon. Der systemweite Hook läuft in einem eigenen Thread: Windows wartet bei JEDER Mausbewegung auf
    /// ihn, er darf also nie an der Oberfläche hängen (sonst ruckelt der Mauszeiger im ganzen System).
    /// </summary>
    sealed class WheelHook : IDisposable
    {
        const int WH_MOUSE_LL = 14, WM_MOUSEWHEEL = 0x020A, WM_QUIT = 0x0012;

        readonly Action<int> onWheel;      // wird im Hook-Thread gerufen -> nur weiterreichen
        readonly Native.HookProc proc;     // Referenz halten, sonst sammelt der GC den Delegate ein
        readonly Native.NOTIFYICONIDENTIFIER icon;
        readonly bool iconKnown;
        IntPtr hook;
        uint threadId;
        Rectangle rect;
        int rectAt;
        bool rectValid;

        public WheelHook(NotifyIcon tray, Action<int> onWheel)
        {
            this.onWheel = onWheel;
            proc = Callback;
            try
            {
                const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
                icon.cbSize = (uint)Marshal.SizeOf(typeof(Native.NOTIFYICONIDENTIFIER));
                icon.hWnd = ((NativeWindow)typeof(NotifyIcon).GetField("window", F).GetValue(tray)).Handle;
                icon.uID = (uint)(int)typeof(NotifyIcon).GetField("id", F).GetValue(tray);
                iconKnown = true;
            }
            catch (Exception ex) { Log.Error("Mausrad", ex); return; }
            new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Mausrad" }.Start();
        }

        void Run()
        {
            threadId = Native.GetCurrentThreadId();
            hook = Native.SetWindowsHookEx(WH_MOUSE_LL, proc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) { Log.Write("Mausrad-Hook nicht möglich, Fehler " + Marshal.GetLastWin32Error()); return; }
            Native.MSG m;
            while (Native.GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
            Native.UnhookWindowsHookEx(hook);
        }

        IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && (int)wParam == WM_MOUSEWHEEL)
            {
                var ms = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                if (OverIcon(ms.x, ms.y)) { onWheel((short)((ms.mouseData >> 16) & 0xFFFF)); return (IntPtr)1; }
            }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        bool OverIcon(int x, int y)
        {
            int now = Environment.TickCount;
            if (!rectValid || unchecked(now - rectAt) > 400)   // die Abfrage geht an den Explorer: beim Scrollen nicht jedes Mal
            {
                var id = icon;
                Native.RECT r;
                rect = iconKnown && Native.Shell_NotifyIconGetRect(ref id, out r) == 0 ? Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom) : Rectangle.Empty;
                rectAt = now; rectValid = true;
            }
            return rect.Contains(x, y);
        }

        public void Dispose() { if (threadId != 0) Native.PostThreadMessage(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); }
    }
}
