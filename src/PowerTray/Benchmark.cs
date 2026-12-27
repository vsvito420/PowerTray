// Benchmark: Leerlauf -> CPU -> GPU -> CPU+GPU -> Abkühlen, mit dem gerade aktiven Lüfterprofil.
// Misst, wie warm CPU, GPU, Spannungswandler, Chipsatz und Gehäuseluft unter Last werden und wie schnell die Lüfter drehen.
//   CPU-Last: eigene Threads auf allen logischen Kernen (niedrige Priorität, damit das Dashboard flüssig bleibt).
//   GPU-Last: WebGL2-Shader in einem eigenen Edge-App-Fenster (nichts zu installieren), passt die Last selbst an.
// Sicherheit: Überschreitet CPU, GPU-Hotspot oder VRM die Grenze, wird die Last der Phase sofort beendet ("zu heiß").
// Ergebnis: %ProgramData%\PowerTray\benchmark.json (vorheriges Ergebnis -> benchmark-vorher.json, fürs Vorher/Nachher).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PowerTray
{
    class BenchPhase
    {
        public string Key, Name;
        public bool Cpu, Gpu;
        public int Seconds;
        public bool Hot;
        public string HotReason;
        public Dictionary<string, float> Avg = new Dictionary<string, float>(), Max = new Dictionary<string, float>();
        public readonly List<KeyValuePair<double, Dictionary<string, float>>> Rows = new List<KeyValuePair<double, Dictionary<string, float>>>();

        /// <summary>Mittelwert über das letzte Drittel (max. 60 s) der aufgezeichneten Werte, Maximum über die ganze Phase.</summary>
        public void Compute()
        {
            if (Rows.Count == 0) return;
            double end = Rows[Rows.Count - 1].Key;
            double from = end - Math.Min(60, Math.Max(10, end / 3));
            var tail = Rows.Where(r => r.Key >= from).Select(r => r.Value).ToList();
            var avg = new Dictionary<string, float>();
            foreach (string k in Rows.SelectMany(r => r.Value.Keys).Distinct())
            {
                var t = tail.Where(d => d.ContainsKey(k)).Select(d => d[k]).ToList();
                if (t.Count > 0) avg[k] = t.Average();
                Max[k] = Rows.Where(r => r.Value.ContainsKey(k)).Max(r => r.Value[k]);
            }
            Avg = avg;
        }

        public float? A(string k) { float v; return Avg.TryGetValue(k, out v) ? (float?)v : null; }
        public float? M(string k) { float v; return Max.TryGetValue(k, out v) ? (float?)v : null; }
    }

    class Benchmark
    {
        static readonly string Dir = Files.DataDir;
        public static readonly string ResultPath = Path.Combine(Dir, "benchmark.json"), PreviousPath = Path.Combine(Dir, "benchmark-vorher.json");

        public List<BenchPhase> Phases = new List<BenchPhase>();
        public List<BenchPhase> Previous;
        public int Index = -1;
        public DateTime PhaseStart, Finished;
        public bool Running;
        public string Profile, Error;
        public int LoadSeconds = 180;
        public float LimitCpu = 95, LimitGpu = 105, LimitVrm = 105;
        public Rectangle AvoidScreenOf;        // GPU-Fenster möglichst nicht auf diesen Bildschirm (Dashboard)

        volatile bool cpuOn;
        readonly List<Thread> threads = new List<Thread>();
        Process gpu;
        string gpuDir;
        static double sink;
        int blind;                              // Takte in Folge ohne Temperatur unter Last
        const int MaxBlind = 5;                 // ~10 s, dann abbrechen

        public bool HasResult { get { return !Running && Phases.Count > 0 && Phases.Any(p => p.Avg.Count > 0); } }
        public BenchPhase Current { get { return Running && Index >= 0 && Index < Phases.Count ? Phases[Index] : null; } }
        public int TotalSeconds { get { return Phases.Sum(p => p.Seconds); } }
        public int ElapsedSeconds { get { return Running ? Phases.Take(Index).Sum(p => p.Seconds) + (int)(DateTime.Now - PhaseStart).TotalSeconds : 0; } }

        public static List<BenchPhase> Plan(int loadSec)
        {
            return new List<BenchPhase>
            {
                new BenchPhase { Key = "idle", Name = L.T("Leerlauf", "Idle"), Seconds = 60 },
                new BenchPhase { Key = "cpu", Name = "CPU", Cpu = true, Seconds = loadSec },
                new BenchPhase { Key = "gpu", Name = "GPU", Gpu = true, Seconds = loadSec },
                new BenchPhase { Key = "both", Name = "CPU+GPU", Cpu = true, Gpu = true, Seconds = loadSec + 60 },
                new BenchPhase { Key = "cool", Name = L.T("Abkühlen", "Cool-down"), Seconds = 60 },
            };
        }

        public Benchmark() { LoadResults(); }

        public void Start(string profile)
        {
            if (Running) return;
            Phases = Plan(LoadSeconds);
            Profile = profile; Error = null; Index = -1; Running = true; blind = 0;
            Next();
        }

        public void Stop(string why)
        {
            if (!Running) return;
            SetLoad(false, false);
            var cur = Current;
            if (cur != null) cur.Compute();
            Running = false; Error = why; Finished = DateTime.Now;
            Save();
        }

        /// <summary>Alle 2 s aus TrayApp.Tick: Werte aufzeichnen, Grenzen prüfen, Phase weiterschalten.</summary>
        public void OnSample(Dictionary<string, float?> v)
        {
            var ph = Current;
            if (ph == null) return;
            double t = (DateTime.Now - PhaseStart).TotalSeconds;
            if (!ph.Hot)
            {
                var row = new Dictionary<string, float>();
                foreach (var kv in v) if (kv.Value.HasValue) row[kv.Key] = kv.Value.Value;
                ph.Rows.Add(new KeyValuePair<double, Dictionary<string, float>>(t, row));
                if (ph.Cpu || ph.Gpu)
                {
                    // Ohne Temperatur gibt es keinen Überhitzungsschutz -> dann auch keine Last.
                    bool seen = (!ph.Cpu || Has(v, "cpuC")) && (!ph.Gpu || Has(v, "gpuHot") || Has(v, "gpuC"));
                    blind = seen ? 0 : blind + 1;
                    if (blind >= MaxBlind) { Stop(L.T("Temperatur nicht mehr lesbar, Last beendet", "temperature no longer readable, load stopped")); return; }
                    string why = Over(v, "cpuC", LimitCpu, "CPU") ?? Over(v, "gpuHot", LimitGpu, "GPU Hotspot") ?? Over(v, "vrm", LimitVrm, "VRM");
                    if (why == null && !Has(v, "gpuHot")) why = Over(v, "gpuC", LimitGpu - 15, "GPU");   // Karten ohne Hotspot-Sensor (NVIDIA)
                    if (why != null) { ph.Hot = true; ph.HotReason = why; SetLoad(false, false); }
                }
            }
            if (t >= ph.Seconds) Next();
        }

        static bool Has(Dictionary<string, float?> v, string k) { float? x; return v.TryGetValue(k, out x) && x.HasValue; }

        static string Over(Dictionary<string, float?> v, string k, float limit, string label)
        {
            float? x;
            return v.TryGetValue(k, out x) && x.HasValue && x.Value >= limit ? label + " " + x.Value.ToString("0") + " °C ≥ " + limit.ToString("0") + " °C" : null;
        }

        void Next()
        {
            var cur = Current;
            if (cur != null) cur.Compute();
            Index++;
            if (Index >= Phases.Count)
            {
                SetLoad(false, false);
                Running = false; Finished = DateTime.Now;
                Save();
                return;
            }
            PhaseStart = DateTime.Now;
            var ph = Phases[Index];
            SetLoad(ph.Cpu, ph.Gpu);
        }

        // ---------------------------------------------------------------- Last

        void SetLoad(bool cpu, bool gpuOn)
        {
            if (cpu && !cpuOn)
            {
                cpuOn = true;
                for (int i = 0; i < Environment.ProcessorCount; i++)
                {
                    var th = new Thread(Burn) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Bench" + i };
                    threads.Add(th); th.Start(this);
                }
            }
            else if (!cpu && cpuOn)
            {
                cpuOn = false;
                foreach (var th in threads) th.Join(500);
                threads.Clear();
            }
            if (gpuOn && gpu == null) StartGpu();
            else if (!gpuOn && gpu != null) StopGpu();
        }

        static void Burn(object o)
        {
            var b = (Benchmark)o;
            double x = 1.0, y = 0.5;
            while (b.cpuOn)
                for (int i = 0; i < 200000; i++) { x = Math.Sqrt(x + i) * 1.0000001; y = y * 0.999999 + Math.Sin(x) * 1e-6; }
            sink = x + y;
        }

        static string FindEdge()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe"))
                    if (k != null && File.Exists(Convert.ToString(k.GetValue("")))) return Convert.ToString(k.GetValue(""));
            }
            catch { }
            foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            {
                string p = Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe");
                if (File.Exists(p)) return p;
            }
            return null;
        }

        void StartGpu()
        {
            string edge = FindEdge();
            if (edge == null) { Error = L.T("Microsoft Edge nicht gefunden - keine GPU-Last", "Microsoft Edge not found - no GPU load"); return; }
            gpuDir = Path.Combine(Path.GetTempPath(), "PowerTray-gpu");
            Directory.CreateDirectory(gpuDir);
            string page = Path.Combine(gpuDir, "last.html");
            File.WriteAllText(page, GpuPage, new UTF8Encoding(false));
            // Fenster auf einen anderen Bildschirm als das Dashboard, sonst mittig auf den Hauptbildschirm
            Screen sc = Screen.AllScreens.FirstOrDefault(s => !s.Bounds.IntersectsWith(AvoidScreenOf)) ?? Screen.PrimaryScreen;
            var wa = sc.WorkingArea;
            int w = Math.Min(1600, wa.Width - 80), h = Math.Min(900, wa.Height - 80);
            string args = "--app=\"" + new Uri(page).AbsoluteUri + "\" --user-data-dir=\"" + Path.Combine(gpuDir, "profil") + "\"" +
                " --no-first-run --no-default-browser-check --disable-gpu-vsync --disable-frame-rate-limit" +
                " --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-background-timer-throttling" +
                " --window-position=" + (wa.X + (wa.Width - w) / 2) + "," + (wa.Y + (wa.Height - h) / 2) + " --window-size=" + w + "," + h;
            try { gpu = Process.Start(new ProcessStartInfo(edge, args) { UseShellExecute = false }); }
            catch (Exception ex) { Error = "Edge: " + ex.Message; gpu = null; }
        }

        void StopGpu()
        {
            try { if (gpu != null && !gpu.HasExited) Process.Start(new ProcessStartInfo("taskkill.exe", "/PID " + gpu.Id + " /T /F") { CreateNoWindow = true, UseShellExecute = false }).WaitForExit(3000); } catch { }
            // Sicherheitsnetz: alle Edge-Prozesse mit unserem eigenen Profilordner beenden (nie die normalen Edge-Fenster)
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedge.exe'"))
                    foreach (ManagementObject o in s.Get())
                    {
                        string cl = Convert.ToString(o["CommandLine"]);
                        if (gpuDir != null && cl.IndexOf(Path.Combine(gpuDir, "profil"), StringComparison.OrdinalIgnoreCase) >= 0)
                            try { Process.GetProcessById(Convert.ToInt32(o["ProcessId"])).Kill(); } catch { }
                    }
            }
            catch { }
            if (gpu != null) gpu.Dispose();
            gpu = null;
        }

        // ---------------------------------------------------------------- Speichern / Laden

        void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                if (File.Exists(ResultPath)) { File.Copy(ResultPath, PreviousPath, true); Previous = Read(PreviousPath); }
                var root = new Dictionary<string, object>
                {
                    { "zeit", Finished.ToString("o") }, { "profil", Profile }, { "abgebrochen", Error },
                    { "phasen", Phases.Where(p => p.Avg.Count > 0).Select(p => (object)new Dictionary<string, object>
                        {
                            { "key", p.Key }, { "name", p.Name }, { "cpuLast", p.Cpu }, { "gpuLast", p.Gpu }, { "sekunden", p.Seconds },
                            { "zuHeiss", p.Hot }, { "grund", p.HotReason },
                            { "mittel", p.Avg.ToDictionary(kv => kv.Key, kv => (object)Math.Round(kv.Value, 1)) },
                            { "max", p.Max.ToDictionary(kv => kv.Key, kv => (object)Math.Round(kv.Value, 1)) },
                        }).ToList() }
                };
                File.WriteAllText(ResultPath, new JavaScriptSerializer().Serialize(root), new UTF8Encoding(false));
            }
            catch (Exception ex) { Error = (Error != null ? Error + " · " : "") + ex.Message; }
        }

        void LoadResults()
        {
            var r = Read(ResultPath);
            if (r != null)
            {
                Phases = r;
                try
                {
                    var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(ResultPath));
                    Profile = Convert.ToString(root["profil"]);
                    Error = root["abgebrochen"] == null ? null : Convert.ToString(root["abgebrochen"]);
                    Finished = DateTime.Parse(Convert.ToString(root["zeit"]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                }
                catch { }
            }
            Previous = Read(PreviousPath);
        }

        static List<BenchPhase> Read(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
                var list = new List<BenchPhase>();
                foreach (Dictionary<string, object> d in (System.Collections.ArrayList)root["phasen"])
                {
                    var p = new BenchPhase
                    {
                        Key = Convert.ToString(d["key"]), Name = Convert.ToString(d["name"]),
                        Cpu = Convert.ToBoolean(d["cpuLast"]), Gpu = Convert.ToBoolean(d["gpuLast"]), Seconds = Convert.ToInt32(d["sekunden"]),
                        Hot = Convert.ToBoolean(d["zuHeiss"]), HotReason = d["grund"] == null ? null : Convert.ToString(d["grund"])
                    };
                    foreach (var kv in (Dictionary<string, object>)d["mittel"]) p.Avg[kv.Key] = Convert.ToSingle(kv.Value, CultureInfo.InvariantCulture);
                    foreach (var kv in (Dictionary<string, object>)d["max"]) p.Max[kv.Key] = Convert.ToSingle(kv.Value, CultureInfo.InvariantCulture);
                    list.Add(p);
                }
                return list;
            }
            catch { return null; }
        }

        // ---------------------------------------------------------------- GPU-Lastseite

        // Fraktal-Shader in 2560x1440. Die Iterationen werden nachgeregelt, bis ein Bild ~45 ms braucht: GPU voll ausgelastet,
        // aber jeder einzelne Zeichenaufruf bleibt weit unter der Treiber-Zeitgrenze (TDR, 2 s).
        const string GpuPage = @"<!doctype html><html><head><meta charset='utf-8'><title>PowerTray GPU-Last</title>
<style>html,body{margin:0;height:100%;background:#0d1117;overflow:hidden;font:14px Segoe UI,sans-serif;color:#e6edf3}
canvas{width:100%;height:100%;display:block}#i{position:fixed;left:12px;top:10px;background:#0d1117cc;padding:6px 10px;border-radius:6px}</style></head>
<body><canvas id='c' width='2560' height='1440'></canvas><div id='i'>PowerTray GPU-Last …</div>
<script>
const c=document.getElementById('c'),info=document.getElementById('i');
const gl=c.getContext('webgl2',{powerPreference:'high-performance',antialias:false});
if(!gl){info.textContent='WebGL2 nicht verfügbar';}
const vs=`#version 300 es
in vec2 p;void main(){gl_Position=vec4(p,0,1);}`;
const fs=`#version 300 es
precision highp float;uniform vec2 res;uniform float t;uniform int it;out vec4 o;
void main(){vec2 uv=(gl_FragCoord.xy*2.-res)/res.y;vec2 z=uv*1.4;vec3 c=vec3(0);
for(int i=0;i<it;i++){z=vec2(z.x*z.x-z.y*z.y,2.*z.x*z.y)+vec2(-.745+.02*sin(t*.21),.186+.02*cos(t*.17));
z=sin(z*1.7)+.3*cos(z.yx*2.3+t);c+=.5+.5*cos(vec3(0,2,4)+length(z)*1.3+t*.4);}
o=vec4(c/float(it),1);}`;
function sh(t,s){const x=gl.createShader(t);gl.shaderSource(x,s);gl.compileShader(x);return x;}
const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);
const b=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,b);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,3,-1,-1,3]),gl.STATIC_DRAW);
const l=gl.getAttribLocation(pr,'p');gl.enableVertexAttribArray(l);gl.vertexAttribPointer(l,2,gl.FLOAT,false,0,0);
const uR=gl.getUniformLocation(pr,'res'),uT=gl.getUniformLocation(pr,'t'),uI=gl.getUniformLocation(pr,'it');
let it=48,last=performance.now(),fps=0,n=0,acc=0;
function f(now){const dt=now-last;last=now;acc+=dt;n++;
if(dt<38)it=Math.min(4000,Math.ceil(it*1.06));else if(dt>60)it=Math.max(8,Math.floor(it*0.9));
gl.viewport(0,0,c.width,c.height);gl.uniform2f(uR,c.width,c.height);gl.uniform1f(uT,now/1000);gl.uniform1i(uI,it);
gl.drawArrays(gl.TRIANGLES,0,3);
if(acc>500){fps=n*1000/acc;n=0;acc=0;info.textContent='PowerTray GPU-Last · '+fps.toFixed(0)+' fps · '+it+' Iterationen · Fenster offen lassen, schließt sich selbst';}
requestAnimationFrame(f);}
requestAnimationFrame(f);
</script></body></html>";
    }
}
