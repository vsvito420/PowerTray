// PowerTray - Energieplan + FanControl-Lüfterkurve per Tray-Icon umschalten.
// Mausrad über dem Icon: hoch = mehr Leistung, runter = leiser. Klick: Menü.
//   PowerTray.cs        Ablauf: 2-s-Takt, Profile, Messwerte        TrayMenu.cs       Icon und Menü
//   Settings.cs         PowerTray.ini                               SettingsWindow.cs Einstellungsfenster
//   FanControlClient.cs Steuerung von FanControl                    Status.cs         Selbstdiagnose
//   Automation.cs       Spiel/Leerlauf/Desktop                      Dashboard.cs, FanModel.cs, Benchmark.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("PowerTray")]
[assembly: AssemblyVersion("1.5.0.0")]
[assembly: AssemblyFileVersion("1.5.0.0")]

namespace PowerTray
{
    partial class TrayApp : ApplicationContext
    {
        const int MaxSamples = 1800;   // 60 min bei 2 s

        public readonly string ExePath = Application.ExecutablePath;
        public readonly string IniPath;
        public readonly bool FirstRun;
        public Settings Cfg;
        public readonly FanControlClient Fc;
        public readonly Automation Auto = new Automation();
        public readonly Benchmark Bench = new Benchmark();
        public readonly LiveData Live = new LiveData();
        public readonly FanConfig FanCfg = new FanConfig();
        public readonly List<Sample> Samples = new List<Sample>();
        public List<FanGroup> Groups = new List<FanGroup>();
        public List<TempRow> Temps = new List<TempRow>();
        public float? CpuTemp, GpuTemp, GpuHotspot, GpuLoad;
        public readonly string MeasurePath = Path.Combine(Files.DataDir, "messung.json");

        readonly PowerTray.Sensors.CpuPower cpuSensor = new PowerTray.Sensors.CpuPower();
        readonly PowerTray.Sensors.GpuPower gpuSensor = new PowerTray.Sensors.GpuPower();
        readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 2000 };
        readonly Control invoker = new Control();
        readonly WheelHook wheel;
        readonly DateTime started = DateTime.Now;
        Dashboard dash;
        SettingsWindow settingsWindow;
        Guid lastPlan = Guid.Empty;
        int groupsVersion = -1;
        DateTime staleSince = DateTime.MinValue;
        bool staleReported;

        public List<Profile> Profiles { get { return Cfg.Profiles; } }
        public int ActiveIndex { get { Guid a = Power.Active(); return Profiles.FindIndex(p => p.Plan == a); } }
        public string CpuSource { get { return cpuSensor.Ok ? "Windows Energy Meter" : null; } }
        public string GpuSource { get { return gpuSensor.Ok ? gpuSensor.Source : null; } }

        public TrayApp()
        {
            IniPath = Path.Combine(Path.GetDirectoryName(ExePath), "PowerTray.ini");
            invoker.CreateControl();
            Fc = new FanControlClient(Balloon);
            FirstRun = !File.Exists(IniPath);
            if (FirstRun) File.WriteAllText(IniPath, Settings.DefaultIni(Power.List()), new System.Text.UTF8Encoding(true));
            Log.Write("PowerTray " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3) + " gestartet: " + ExePath);

            InitTray();
            LoadSettings();
            lastPlan = Power.Active();
            wheel = new WheelHook(tray, delta => invoker.BeginInvoke((MethodInvoker)delegate { OnWheel(delta); }));

            // Beim Start Lüfterkurve passend zum aktiven Energieplan setzen (mit Automatik erledigt das der erste Takt).
            int idx = ActiveIndex;
            if (!Auto.S.Enabled && idx >= 0) Fc.Apply(Profiles[idx].FanConfig);
            OnTimer();
            RefreshIcon();
            poll.Tick += delegate { OnTimer(); };
            poll.Start();
            ThreadPool.QueueUserWorkItem(delegate { Autostart.Migrate(ExePath); HardwareInfo.Load(); });
        }

        // ---------- 2-s-Takt ----------

        void OnTimer()
        {
            Step("Energieplan", CheckExternalPlan);
            Step("FanControl", CheckFanControl);
            Step("Messwerte", Measure);
            Step("Benchmark", RunBenchmark);
            Step("Automatik", RunAutomation);
            if (dash != null && !dash.IsDisposed && dash.Visible && dash.WindowState != FormWindowState.Minimized) dash.Invalidate();
        }

        // Ein Fehler in einem Teil (z. B. Sensor weg) darf die anderen nicht anhalten.
        static void Step(string name, Action a) { try { a(); } catch (Exception ex) { Log.Error(name, ex); } }

        // Plan wurde woanders gewechselt (Windows-Einstellungen, Spiel-Launcher) -> passende Lüfterkurve nachziehen.
        void CheckExternalPlan()
        {
            Guid active = Power.Active();
            if (active == lastPlan) return;
            lastPlan = active;
            int idx = Profiles.FindIndex(p => p.Plan == active);
            Log.Write("Energieplan außerhalb von PowerTray gewechselt: " + (idx >= 0 ? Profiles[idx].Name : Power.Name(active)));
            Auto.ManualOverride = Auto.S.Enabled;
            if (idx >= 0 && !FanControlClient.Same(Profiles[idx].FanConfig, Fc.Current)) Fc.Apply(Profiles[idx].FanConfig);
            RefreshIcon();
        }

        void CheckFanControl()
        {
            if (Fc.Sync()) RefreshIcon();
            int idx = ActiveIndex;
            if (Cfg.Watchdog) Fc.Watchdog(idx >= 0 ? Profiles[idx].FanConfig : null);

            // FanControl läuft, liefert aber nichts mehr: meist nach einem FanControl-Update. Einmal melden statt still weiterlaufen.
            bool stale = Fc.Installed && Status.PluginInstalled(Fc) && FanControlClient.IsRunning() && !Live.Fresh;
            if (!stale) { staleSince = DateTime.MinValue; staleReported = false; return; }
            if (staleSince == DateTime.MinValue) staleSince = DateTime.Now;
            if (staleReported || (DateTime.Now - staleSince).TotalSeconds < 90) return;
            staleReported = true;
            Log.Write("FanControl läuft, liefert aber seit 90 s keine Sensordaten");
            Balloon(L.T("FanControl liefert keine Sensordaten", "FanControl delivers no sensor data"), L.T("Hier klicken für die Statusprüfung.", "Click here for the status check."), ToolTipIcon.Warning, delegate { ShowSettings(true); });
        }

        void Measure()
        {
            Live.Read();
            float? watts = null, cores, load = null;
            cpuSensor.Sample(out watts, out cores, out load);
            var smp = new Sample { T = DateTime.Now, Cpu = watts ?? Live.CpuWatts(), Gpu = gpuSensor.Ok ? gpuSensor.Watts() : null, Load = load, Profile = ActiveIndex };
            GpuTemp = gpuSensor.EdgeTemp(); GpuHotspot = gpuSensor.HotspotTemp(); GpuLoad = gpuSensor.Load();
            CpuTemp = IniSensor("CpuTemp") ?? Live.CpuTemp();
            smp.CpuTemp = CpuTemp; smp.GpuTemp = GpuHotspot ?? GpuTemp;
            BuildTemps(smp);

            FanCfg.Load(Fc.Resolve(Fc.Current));
            if (FanCfg.Version != groupsVersion) { Groups = CaseLayout.Build(Cfg.Case, FanCfg); groupsVersion = FanCfg.Version; }
            foreach (var g in Groups)
            {
                if (g.Pos == FanPos.Gpu) { g.Percent = gpuSensor.FanPct() ?? (float?)Live.Get(g.ControlId); g.Rpm = gpuSensor.FanRpm() ?? (float?)Live.Get(g.FanId); }
                else { g.Percent = (float?)Live.Get(g.ControlId); g.Rpm = (float?)Live.Get(g.FanId); }
                g.Demands.Clear();
                g.Mix = MixKind.Max;
                var ctl = FanCfg.Control(g.NickName);
                if (ctl != null && ctl.Enabled)
                {
                    FanCfg.Leaves(ctl.CurveName, id => SensorValue(id, smp), g.Demands);
                    g.Mix = FanCfg.MixOf(ctl.CurveName);
                }
                smp.Fan[g.Id] = g.Percent;
                foreach (var d in g.Demands) smp.Demand[g.Id + "/" + d.Key.Name] = d.Value;
            }
            Samples.Add(smp);
            if (Samples.Count > MaxSamples + 100) Samples.RemoveRange(0, Samples.Count - MaxSamples);
        }

        void RunBenchmark()
        {
            if (!Bench.Running || Samples.Count == 0) return;
            Bench.OnSample(BenchValues(Samples[Samples.Count - 1]));
            if (Bench.Running) return;
            Log.Write("Benchmark beendet" + (Bench.Error != null ? ": " + Bench.Error : ""));
            Balloon(L.T("Benchmark fertig", "Benchmark finished"), Bench.Error ?? L.T("Ergebnis im Dashboard.", "Results are in the dashboard."), Bench.Error != null ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }

        void RunAutomation()
        {
            if (Bench.Running) return;   // sonst schaltet z. B. "Leerlauf" mitten im Benchmark um
            string reason;
            if (!Auto.Evaluate(out reason) || !Auto.S.Enabled) return;
            int target = Auto.ProfileFor(Auto.State);
            if (target < 0 || target >= Profiles.Count) return;
            if (target != ActiveIndex) ApplyProfile(target, reason, false);
            else if (!FanControlClient.Same(Profiles[target].FanConfig, Fc.Current)) { Fc.Apply(Profiles[target].FanConfig); RefreshIcon(); }
        }

        // ---------- Profile ----------

        public void ApplyProfile(int idx) { ApplyProfile(idx, L.T("manuell gewählt", "chosen manually"), true); }

        void ApplyProfile(int idx, string reason, bool manual)
        {
            if (idx < 0 || idx >= Profiles.Count) return;
            Profile p = Profiles[idx];
            Log.Write("Profil " + p.Name + " (" + reason + ")");
            if (manual) Auto.ManualOverride = Auto.S.Enabled;
            if (Power.SetActive(p.Plan)) lastPlan = p.Plan;   // eigener Wechsel, nicht als "extern" werten
            else
            {
                Log.Write("Energieplan " + p.Plan + " lässt sich nicht aktivieren");
                Balloon(L.T("Energieplan fehlt", "Power plan missing"), "\"" + p.Name + "\": " + L.T("Diesen Energieplan gibt es nicht mehr. In den Einstellungen einen anderen wählen.", "This power plan no longer exists. Pick another one in the settings."), ToolTipIcon.Error, delegate { ShowSettings(false); });
            }
            Fc.Apply(p.FanConfig);
            RefreshIcon();
        }

        // ---------- Messwerte ----------

        float? IniSensor(string key)
        {
            string id;
            if (Cfg.Sensors == null || !Cfg.Sensors.TryGetValue(key, out id) || id.Length == 0) return null;
            return id.StartsWith("ADLX/") ? GpuById(id) : (float?)Live.Get(id);
        }

        float? GpuById(string id) { return id.IndexOf("Hotspot", StringComparison.OrdinalIgnoreCase) >= 0 ? GpuHotspot : GpuTemp; }

        /// <summary>Wert einer FanControl-Sensor-ID, so gut PowerTray ihn kennt.</summary>
        float? SensorValue(string id, Sample s)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (id.Contains("WattSensors/"))
            {
                if (id.EndsWith("/cpu/package") || id.EndsWith("/cpu/cores")) return s.Cpu;
                if (id.EndsWith("/gpu/board")) return s.Gpu;
                return id.EndsWith("/total") && s.Cpu.HasValue && s.Gpu.HasValue ? s.Cpu + s.Gpu : null;
            }
            bool gpuTemp = id.IndexOf("gpu", StringComparison.OrdinalIgnoreCase) >= 0 && id.IndexOf("temp", StringComparison.OrdinalIgnoreCase) >= 0;
            return (float?)Live.Get(id) ?? (id.StartsWith("ADLX/") || gpuTemp ? GpuById(id) : null);
        }

        // Temperaturzeilen fürs Dashboard. Board-Sensoren kommen aus [Sensoren] (VRM, Chipsatz, Gehaeuseluft).
        void BuildTemps(Sample smp)
        {
            var list = new List<TempRow>();
            Action<string, string, float?, float, float, float, string> add = (key, label, v, lo, hi, warn, sub) =>
            {
                if (!v.HasValue) return;
                list.Add(new TempRow { Key = key, Label = label, Value = v, Lo = lo, Hi = hi, Warn = warn, Sub = sub });
                smp.Temps[key] = v;
            };
            add("cpuC", "CPU", CpuTemp, 30, 100, 90, Unit(smp.Cpu, " W") + " · " + Unit(smp.Load, " %"));
            add("gpuHot", L.T("GPU Hotspot", "GPU hotspot"), GpuHotspot, 30, 110, 100, Unit(smp.Gpu, " W") + " · " + Unit(GpuLoad, " %"));
            add("gpuC", L.T("GPU Chip", "GPU edge"), GpuTemp, 30, 100, 90, GpuHotspot.HasValue ? null : Unit(smp.Gpu, " W") + " · " + Unit(GpuLoad, " %"));
            float? vrm = IniSensor("VRM"), pch = IniSensor("Chipsatz"), air = IniSensor("Gehaeuseluft");
            add("vrm", L.T("Sockel/VRM", "Socket/VRM"), vrm, 25, 105, 95, Rise("vrm", vrm));
            add("pch", L.T("Chipsatz", "Chipset"), pch, 25, 85, 75, Rise("pch", pch));
            add("case", L.T("Gehäuseluft", "Case air"), air, 20, 50, 45, Rise("case", air));
            Temps = list;
        }

        static string Unit(float? v, string unit) { return (v.HasValue ? v.Value.ToString("0") : "–") + unit; }

        /// <summary>Anstieg gegenüber dem Tiefstwert der letzten 60 min - zeigt Wärmestau unabhängig von der Raumtemperatur.</summary>
        string Rise(string key, float? v)
        {
            if (!v.HasValue) return null;
            float min = v.Value;
            foreach (var s in Samples) { float? x; if (s.Temps.TryGetValue(key, out x) && x.HasValue && x.Value < min) min = x.Value; }
            return "+" + (v.Value - min).ToString("0") + L.T("° ggü. Tief", "° vs. low");
        }

        // ---------- Benchmark ----------

        Dictionary<string, float?> BenchValues(Sample smp)
        {
            var v = new Dictionary<string, float?>(smp.Temps);
            v["cpuW"] = smp.Cpu; v["gpuW"] = smp.Gpu; v["cpuLoad"] = smp.Load; v["gpuLoad"] = GpuLoad;
            foreach (var g in Groups) v["rpm:" + g.Label] = g.Rpm;
            return v;
        }

        public void StartBenchmark()
        {
            if (Bench.Running) return;
            if (!CpuTemp.HasValue)
            {
                MessageBox.Show(L.T("Ohne CPU-Temperatur kann PowerTray die Last nicht rechtzeitig abschalten. FanControl mit dem WattSensors-Plugin muss laufen (siehe Einstellungen → Status).",
                                    "Without a CPU temperature PowerTray cannot stop the load in time. FanControl with the WattSensors plugin must be running (see Settings → Status)."),
                    "PowerTray Benchmark", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            int idx = ActiveIndex;
            string prof = idx >= 0 ? Profiles[idx].Name : Power.Name(Power.Active());
            int min = (Benchmark.Plan(Bench.LoadSeconds).Sum(p => p.Seconds) + 59) / 60;
            if (MessageBox.Show(L.T("Benchmark mit dem Profil \"", "Run the benchmark with profile \"") + prof + "\"?\n\n" +
                    L.T("Ablauf (~" + min + " min): Leerlauf → CPU-Volllast → GPU-Volllast → beides → Abkühlen.\n" +
                        "Für die GPU-Last öffnet sich ein Edge-Fenster mit einer Grafik - bitte offen lassen.\n" +
                        "Die Lüfter werden laut. Die Automatik pausiert so lange.\n\n" +
                        "Sicherheit: über CPU " + Bench.LimitCpu + " °C / GPU-Hotspot " + Bench.LimitGpu + " °C / VRM " + Bench.LimitVrm + " °C wird die Last sofort beendet.",
                        "Sequence (~" + min + " min): idle → full CPU load → full GPU load → both → cool-down.\n" +
                        "An Edge window with a graphics load opens for the GPU part - please keep it open.\n" +
                        "Fans will get loud. Automation is paused meanwhile.\n\n" +
                        "Safety: load stops immediately above CPU " + Bench.LimitCpu + " °C / GPU hotspot " + Bench.LimitGpu + " °C / VRM " + Bench.LimitVrm + " °C."),
                    "PowerTray Benchmark", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            Bench.AvoidScreenOf = dash != null && !dash.IsDisposed && dash.Visible ? dash.Bounds : Rectangle.Empty;
            Log.Write("Benchmark gestartet, Profil " + prof);
            Bench.Start(prof);
        }

        public void StopBenchmark() { Bench.Stop(L.T("vom Nutzer abgebrochen", "stopped by user")); }

        /// <summary>Laufendes Spiel hart beenden (nach Rückfrage).</summary>
        public void KillGame()
        {
            var procs = Auto.GameProcesses();
            try
            {
                if (procs.Count == 0) { Balloon(L.T("Kein Spiel gefunden", "No game found"), L.T("Kein laufender Prozess gehört zu einem Spiel.", "No running process belongs to a game."), ToolTipIcon.Info); return; }
                string names = string.Join(", ", procs.Select(x => x.ProcessName).Distinct().ToArray());
                if (MessageBox.Show(L.T("Spiel hart beenden?\n\n", "Force-quit the game?\n\n") + names + L.T("\n\nNicht gespeicherter Fortschritt geht verloren.", "\n\nUnsaved progress will be lost."),
                        "PowerTray", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
                int failed = 0;
                foreach (var x in procs) try { if (!x.HasExited) x.Kill(); } catch { failed++; }
                Log.Write("Spiel beendet: " + names + (failed > 0 ? " (" + failed + " fehlgeschlagen)" : ""));
                if (failed > 0)
                    Balloon(L.T("Nicht alles beendet", "Not everything closed"), failed + L.T(" Prozess(e) brauchen Adminrechte (z. B. Anti-Cheat). Task-Manager als Admin nutzen.", " process(es) need admin rights (e.g. anti-cheat). Use Task Manager as admin."), ToolTipIcon.Warning);
            }
            finally { foreach (var x in procs) x.Dispose(); }
        }

        // ---------- Einstellungen und Fenster ----------

        public void LoadSettings()
        {
            Cfg = Settings.From(IniFile.Load(IniPath));
            Auto.S = Cfg.Auto;
            Auto.Reset();
            Bench.LoadSeconds = Cfg.BenchSeconds; Bench.LimitCpu = Cfg.LimitCpu; Bench.LimitGpu = Cfg.LimitGpu; Bench.LimitVrm = Cfg.LimitVrm;
            Fc.Configure(Cfg.FanControlExe, Cfg.FanConfigFolder);
            groupsVersion = -1;   // Lüftergruppen neu aufbauen
            RefreshIcon();
        }

        /// <summary>INI ändern und neu laden. False (mit Meldung), wenn die Datei nicht beschreibbar ist.</summary>
        public bool EditIni(Action<IniFile> change, bool reload)
        {
            try
            {
                var ini = IniFile.Load(IniPath);
                change(ini);
                ini.Save(IniPath);
                if (reload) LoadSettings();
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("PowerTray.ini speichern", ex);
                Balloon(L.T("Einstellungen nicht gespeichert", "Settings not saved"), ex.Message, ToolTipIcon.Error);
                return false;
            }
        }

        public void SaveDashboardBounds(Rectangle b, bool max)
        {
            Cfg.DashboardBounds = b; Cfg.DashboardMaximized = max;
            EditIni(ini => ini.Set("Dashboard", "Position", b.X + "," + b.Y + "," + b.Width + "," + b.Height + "," + (max ? 1 : 0)), false);
        }

        public void Invoke(MethodInvoker a) { invoker.BeginInvoke(a); }

        public void ShowDashboard()
        {
            if (dash == null || dash.IsDisposed) dash = new Dashboard(this);
            Front(dash);
        }

        public void ShowSettings(bool status)
        {
            if (settingsWindow == null || settingsWindow.IsDisposed) settingsWindow = new SettingsWindow(this);
            Front(settingsWindow);
            if (status) settingsWindow.ShowStatus();
        }

        static void Front(Form f)
        {
            f.Show();
            if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
            f.Activate();
        }

        protected override void ExitThreadCore()
        {
            poll.Stop();
            Bench.Stop(L.T("PowerTray beendet", "PowerTray exited"));
            if (dash != null && !dash.IsDisposed) dash.Close();
            wheel.Dispose();
            cpuSensor.Dispose();
            gpuSensor.Dispose();
            tray.Visible = false;
            tray.Dispose();
            Log.Write("PowerTray beendet");
            base.ExitThreadCore();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Für install.ps1/uninstall.ps1: "--autostart=on|off" setzt nur den Autostart und beendet sich (Exitcode 0 = ok).
            string au = args.FirstOrDefault(a => a.StartsWith("--autostart=", StringComparison.OrdinalIgnoreCase));
            if (au != null)
            {
                string err = Autostart.Set(au.EndsWith("=on", StringComparison.OrdinalIgnoreCase), Application.ExecutablePath);
                if (err != null) Log.Write("Autostart: " + err);
                Environment.Exit(err == null ? 0 : 1);
            }
            // Läuft PowerTray schon, reicht ein zweiter Start den Wunsch nur weiter: --dashboard, --settings oder --profile=<Name>.
            bool wantDash = args.Any(a => a.Equals("--dashboard", StringComparison.OrdinalIgnoreCase));
            bool wantSettings = args.Any(a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
            string prof = args.Where(a => a.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase)).Select(a => a.Substring(10)).FirstOrDefault();
            bool created;
            using (var m = new Mutex(true, @"Local\PowerTray_SingleInstance", out created))
            {
                if (!created) { Remote.Send(prof != null ? "profile=" + prof : wantDash ? "dashboard" : "settings"); return; }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Log.Error("Oberfläche", e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("ABSTURZ: " + e.ExceptionObject);
                TrayApp app;
                try { app = new TrayApp(); }
                catch (Exception ex)
                {
                    Log.Error("Start", ex);
                    MessageBox.Show(L.T("PowerTray konnte nicht starten:\n\n", "PowerTray could not start:\n\n") + ex.Message, "PowerTray", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                Remote.Listen(cmd => app.Invoke(delegate { app.OnCommand(cmd); }));
                if (prof != null) app.OnCommand("profile=" + prof);
                if (wantDash || app.Cfg.DashboardOnStart) app.ShowDashboard();
                if (wantSettings || app.FirstRun) app.ShowSettings(false);
                Application.Run(app);
            }
        }
    }
}
