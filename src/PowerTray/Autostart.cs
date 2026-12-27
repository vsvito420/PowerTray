// Autostart über die Windows-Aufgabenplanung: eine Anmelde-Aufgabe nur für den aktuellen Benutzer (keine Adminrechte nötig).
// Warum nicht HKCU\...\Run? Wird PowerTray aus einer paketierten App heraus gestartet oder installiert (z. B. aus der
// Claude-Desktop-App, MSIX), landen Registry- und AppData-Schreibzugriffe in deren privatem, virtuellem Bereich.
// Windows sieht so einen Run-Eintrag beim Anmelden nie. Die Aufgabenplanung ist ein Systemdienst und davon nicht betroffen.
using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace PowerTray
{
    static class Autostart
    {
        public const string TaskName = "PowerTray";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool IsOn() { string o; return Schtasks("/Query /TN \"" + TaskName + "\"", out o) == 0; }

        /// <summary>FanControl richtet beim Haken "Mit Windows starten" selbst eine Aufgabe "FanControl" ein (mit Adminrechten).</summary>
        public static bool FanControlIsOn() { string o; return Schtasks("/Query /TN \"FanControl\"", out o) == 0; }

        /// <summary>Alter Eintrag aus Version 1.4 und älter (HKCU\...\Run).</summary>
        public static bool LegacyRunEntry()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(TaskName) != null; }
            catch { return false; }
        }

        /// <summary>Ein- oder ausschalten. Gibt null zurück oder eine Fehlermeldung.</summary>
        public static string Set(bool on, string exe)
        {
            try { using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.DeleteValue(TaskName, false); } catch { }
            string o;
            if (!on)
            {
                if (!IsOn()) return null;
                return Schtasks("/Delete /TN \"" + TaskName + "\" /F", out o) == 0 ? null : o.Trim();
            }
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            // 15 s Verzögerung: FanControl (startet als Admin-Aufgabe) ist dann meist schon da und schreibt live.json.
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Description>PowerTray: Energieplan + Lüfterprofil im Tray</Description></RegistrationInfo>\r\n" +
                "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + SecurityElement.Escape(user) + "</UserId><Delay>PT15S</Delay></LogonTrigger></Triggers>\r\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + SecurityElement.Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
                "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>6</Priority><Enabled>true</Enabled></Settings>\r\n" +
                "  <Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(exe) + "</Command><WorkingDirectory>" + SecurityElement.Escape(Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions>\r\n" +
                "</Task>\r\n";
            string file = Path.Combine(Path.GetTempPath(), "PowerTray-autostart.xml");
            try
            {
                File.WriteAllText(file, xml, Encoding.Unicode);
                return Schtasks("/Create /TN \"" + TaskName + "\" /XML \"" + file + "\" /F", out o) == 0 ? null : o.Trim();
            }
            catch (Exception ex) { return ex.Message; }
            finally { try { File.Delete(file); } catch { } }
        }

        /// <summary>Programmpfad, den die Autostart-Aufgabe startet (null = keine Aufgabe).</summary>
        public static string TaskCommand()
        {
            string o;
            if (Schtasks("/Query /TN \"" + TaskName + "\" /XML", out o) != 0) return null;
            var m = System.Text.RegularExpressions.Regex.Match(o, "<Command>(.*?)</Command>");
            return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim('"') : null;
        }

        /// <summary>Beim Start: alten Run-Eintrag (bis 1.4) in eine Aufgabe umwandeln und Verknüpfungen auf diese EXE zeigen lassen.</summary>
        public static void Migrate(string exe)
        {
            if (LegacyRunEntry() && !IsOn()) Set(true, exe);
            FollowExe(exe);
        }

        /// <summary>
        /// Nach dem Verschieben (z. B. nach C:\Tools\PowerTray): Autostart-Aufgabe und Startmenü-Verknüpfungen auf diese EXE
        /// umbiegen. Nicht, solange die alte EXE noch da ist: ein Probelauf aus dem Download-Ordner darf die Installation nicht
        /// kapern. Und nicht aus einem App-Container heraus - dort wären die Verknüpfungen nur virtuell.
        /// </summary>
        public static void FollowExe(string exe)
        {
            if (InPackageCache(exe)) return;
            try
            {
                string cmd = TaskCommand();
                bool here = string.Equals(cmd, exe, StringComparison.OrdinalIgnoreCase);
                if (cmd != null && !here && !File.Exists(cmd)) here = Set(true, exe) == null;
                if (!here) return;
            }
            catch (Exception ex) { Log.Error("Autostart", ex); return; }
            try
            {
                object sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                Shortcut(sh, Path.Combine(dir, "PowerTray.lnk"), exe, "", "Energieplan + Lüfterkurve umschalten");
                Shortcut(sh, Path.Combine(dir, "PowerTray Dashboard.lnk"), exe, "--dashboard", "PowerTray Dashboard");
                System.Runtime.InteropServices.Marshal.ReleaseComObject(sh);
            }
            catch { }
        }

        static void Shortcut(object sh, string lnk, string exe, string args, string desc)
        {
            const System.Reflection.BindingFlags Call = System.Reflection.BindingFlags.InvokeMethod, GetP = System.Reflection.BindingFlags.GetProperty, SetP = System.Reflection.BindingFlags.SetProperty;
            object s = sh.GetType().InvokeMember("CreateShortcut", Call, null, sh, new object[] { lnk });
            Type t = s.GetType();
            string cur = Convert.ToString(t.InvokeMember("TargetPath", GetP, null, s, null));
            if (File.Exists(lnk) && string.Equals(cur, exe, StringComparison.OrdinalIgnoreCase)) return;
            t.InvokeMember("TargetPath", SetP, null, s, new object[] { exe });
            t.InvokeMember("Arguments", SetP, null, s, new object[] { args });
            t.InvokeMember("WorkingDirectory", SetP, null, s, new object[] { Path.GetDirectoryName(exe) });
            t.InvokeMember("Description", SetP, null, s, new object[] { desc });
            t.InvokeMember("Save", Call, null, s, null);
        }

        /// <summary>True, wenn die EXE im privaten Ordner einer paketierten App liegt (…\Packages\…\LocalCache\…).</summary>
        public static bool InPackageCache(string exe)
        {
            return exe.IndexOf(@"\Packages\", StringComparison.OrdinalIgnoreCase) >= 0 && exe.IndexOf(@"\LocalCache\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static readonly Encoding Oem = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);

        static int Schtasks(string args, out string output)
        {
            output = "";
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Oem, StandardErrorEncoding = Oem
                };
                using (var p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } return -1; }
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { output = ex.Message; return -1; }
        }
    }
}
