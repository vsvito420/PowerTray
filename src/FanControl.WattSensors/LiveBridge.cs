// LiveBridge: liest Board- und CPU-Sensoren (Temperaturen, Lüfter-RPM, Lüfter-%) über die LibreHardwareMonitor-
// Bibliothek, die FanControl ohnehin geladen hat, und schreibt sie alle 2 s nach %ProgramData%\PowerTray\live.json.
// Die eigene Sitzung wird erst OpenDelaySeconds nach dem ersten Tick geöffnet: FanControl (ab V290/V291) wählt beim Start
// den Treiber, und das schlägt fehl, solange schon eine Computer-Sitzung offen ist ("Close all computer sessions ...").
// Nur lesend - es werden keine Lüfter angesteuert. PowerTray (ohne Adminrechte) liest die Datei fürs Dashboard.
using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace FanControl.WattSensors
{
    class LiveBridge : IDisposable
    {
        const double OpenDelaySeconds = 10, RetrySeconds = 60;
        readonly Action<string> log;
        object computer;
        DateTime last = DateTime.MinValue, openAt = DateTime.MinValue;
        readonly string path;
        public string Error;
        bool disposed;

        public LiveBridge(Action<string> log)
        {
            this.log = log;
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PowerTray");
            path = Path.Combine(dir, "live.json");
            try { Directory.CreateDirectory(dir); } catch (Exception ex) { Error = ex.Message; }
        }

        void Open()
        {
            object c = null;
            try
            {
                Assembly asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "LibreHardwareMonitorLib");
                if (asm == null)
                {
                    string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LibreHardwareMonitorLib.dll");
                    if (File.Exists(p)) asm = Assembly.LoadFrom(p);
                }
                if (asm == null) throw new FileNotFoundException("LibreHardwareMonitorLib nicht gefunden");
                Type t = asm.GetType("LibreHardwareMonitor.Hardware.Computer");
                c = Activator.CreateInstance(t);
                t.GetProperty("IsMotherboardEnabled").SetValue(c, true, null);
                t.GetProperty("IsCpuEnabled").SetValue(c, true, null);
                t.GetMethod("Open", Type.EmptyTypes).Invoke(c, null);
                computer = c;
                log("LiveBridge: ok");
            }
            catch (Exception ex)
            {
                CloseSession(c); // keine halb offene Sitzung zurücklassen, die FanControl blockieren würde
                string msg = (ex.InnerException ?? ex).Message;
                if (msg != Error) log("LiveBridge: " + msg);
                Error = msg;
            }
        }

        public bool Ok { get { return computer != null; } }

        static object P(object o, string name) { return o.GetType().GetProperty(name).GetValue(o, null); }

        public void Tick() { Tick(null); }

        /// <param name="extra">optional: weiteres JSON-Feld (z. B. "\"pt\":{...}"), wird ans Wurzelobjekt angehängt</param>
        public void Tick(Func<string> extra)
        {
            DateTime now = DateTime.UtcNow;
            if (disposed) return;
            if (computer == null)
            {
                if (openAt == DateTime.MinValue) openAt = now.AddSeconds(OpenDelaySeconds);
                if (now < openAt) return;
                openAt = now.AddSeconds(RetrySeconds);
                Open();
                if (computer == null) return;
            }
            if ((now - last).TotalSeconds < 2) return;
            last = now;
            try
            {
                var sb = new StringBuilder();
                sb.Append("{\"t\":\"").Append(DateTime.Now.ToString("o")).Append("\",\"hw\":[");
                bool firstHw = true;
                foreach (object hw in (IEnumerable)P(computer, "Hardware"))
                {
                    hw.GetType().GetMethod("Update").Invoke(hw, null);
                    foreach (object sub in (IEnumerable)P(hw, "SubHardware")) sub.GetType().GetMethod("Update").Invoke(sub, null);
                    if (!firstHw) sb.Append(',');
                    firstHw = false;
                    sb.Append("{\"name\":").Append(Q((string)P(hw, "Name"))).Append(",\"type\":").Append(Q(P(hw, "HardwareType").ToString())).Append(",\"s\":[");
                    bool first = true;
                    AppendSensors(sb, hw, ref first);
                    foreach (object sub in (IEnumerable)P(hw, "SubHardware")) AppendSensors(sb, sub, ref first);
                    sb.Append("]}");
                }
                sb.Append("]");
                string ex = extra != null ? extra() : null;
                if (!string.IsNullOrEmpty(ex)) sb.Append(',').Append(ex);
                sb.Append('}');
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex) { Error = (ex.InnerException ?? ex).Message; }
        }

        static void AppendSensors(StringBuilder sb, object hw, ref bool first)
        {
            foreach (object s in (IEnumerable)P(hw, "Sensors"))
            {
                string type = P(s, "SensorType").ToString();
                if (type != "Temperature" && type != "Fan" && type != "Control" && type != "Power" && type != "Load") continue;
                object v = P(s, "Value");
                if (v == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"id\":").Append(Q(P(s, "Identifier").ToString()))
                  .Append(",\"n\":").Append(Q((string)P(s, "Name")))
                  .Append(",\"k\":").Append(Q(type))
                  .Append(",\"v\":").Append(((float)v).ToString("0.#", CultureInfo.InvariantCulture)).Append('}');
            }
        }

        static string Q(string s)
        {
            return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        static void CloseSession(object c)
        {
            try { if (c != null) c.GetType().GetMethod("Close").Invoke(c, null); } catch { }
        }

        public void Dispose()
        {
            disposed = true;
            CloseSession(computer);
            computer = null;
        }
    }
}
