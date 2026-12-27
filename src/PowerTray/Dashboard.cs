// Dashboard: zeigt den PC als Modell - Lüfter mit Live-%/RPM, Wärmequellen, Luftdruck -, die Automatik-Regeln
// und pro Lüftergruppe, welche FanControl-Kurve gerade wie viel will (Überlagerung, Ergebnis dick).
// Zwei Layouts: breit, oder schmal/hoch (< 760 px, z. B. am Bildschirmrand angedockt).
// Ruhig: keine Animationen, Neuzeichnen nur alle 2 s und nur wenn sichtbar. F11 = Vollbild.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace PowerTray
{
    class Dashboard : Form
    {
        static readonly Color Bg = Hex("#0D1117"), Panel = Hex("#151B23"), Line = Hex("#2A3340"),
            Ink = Hex("#E6EDF3"), Muted = Hex("#8B949E"), Dim = Hex("#4D5663"),
            Cool = Hex("#79C0FF"), Warm = Hex("#FFA657"), Hot = Hex("#FF7B72"), Good = Hex("#7EE787"), Air = Hex("#56D4DD");
        static readonly Color[] Series = { Hex("#79C0FF"), Hex("#FFA657"), Hex("#D2A8FF"), Hex("#7EE787"), Hex("#FF7B72"), Hex("#E3B341") };

        readonly TrayApp app;
        // Gezeichnet wird in logischen Pixeln (96 dpi); zoom rechnet auf den Bildschirm um, auf dem das Fenster gerade liegt.
        float zoom;
        Font fTitle, fBody, fBold, fBig, fNumS, fNumM;
        bool fullscreen, docked;
        Rectangle restoreBounds;
        Rectangle killBtn, dockBtn, benchBtn, settingsBtn;   // logische Pixel
        List<MeasureStep> measure; DateTime measureStamp;

        class MeasureStep { public string Name, Sub; public int CpuFan, CaseFan; public double? C, W; public bool Hot, Profile; }

        public Dashboard(TrayApp app)
        {
            this.app = app;
            base.Text = "PowerTray Dashboard";
            BackColor = Bg; ForeColor = Ink;
            Icon = Icon.ExtractAssociatedIcon(app.ExePath);
            MinimumSize = new Size(340, 560);
            StartPosition = FormStartPosition.Manual;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.F11) ToggleFullscreen(); else if (e.KeyCode == Keys.Escape && fullscreen) ToggleFullscreen(); };
            MouseClick += OnClick;
            MouseMove += (s, e) => { var p = Logical(e.Location); Cursor = killBtn.Contains(p) || dockBtn.Contains(p) || benchBtn.Contains(p) || settingsBtn.Contains(p) ? Cursors.Hand : Cursors.Default; };

            Rectangle b = app.Cfg.DashboardBounds;
            if (b.Width > 0 && Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(b))) Bounds = b;
            else { var wa = Screen.PrimaryScreen.WorkingArea; Bounds = new Rectangle(wa.X + 80, wa.Y + 60, 1280, 820); }
            if (app.Cfg.DashboardMaximized) WindowState = FormWindowState.Maximized;
            FormClosing += delegate { if (!fullscreen) app.SaveDashboardBounds(WindowState == FormWindowState.Normal ? Bounds : RestoreBounds, WindowState == FormWindowState.Maximized); };
        }

        void OnClick(object s, MouseEventArgs e)
        {
            var p = Logical(e.Location);
            if (killBtn.Contains(p)) app.KillGame();
            else if (dockBtn.Contains(p)) ToggleDock();
            else if (settingsBtn.Contains(p)) app.ShowSettings(false);
            else if (benchBtn.Contains(p)) { if (app.Bench.Running) app.StopBenchmark(); else app.StartBenchmark(); Invalidate(); }
        }

        void ToggleFullscreen()
        {
            if (!fullscreen) { restoreBounds = Bounds; FormBorderStyle = FormBorderStyle.None; WindowState = FormWindowState.Normal; Bounds = Screen.FromControl(this).Bounds; }
            else { FormBorderStyle = FormBorderStyle.Sizable; Bounds = restoreBounds; }
            fullscreen = !fullscreen;
        }

        // Schmal und hoch an den rechten Rand des aktuellen Monitors andocken (und zurück).
        void ToggleDock()
        {
            if (fullscreen) ToggleFullscreen();
            WindowState = FormWindowState.Normal;
            if (!docked) { restoreBounds = Bounds; var wa = Screen.FromControl(this).WorkingArea; int w = Math.Min(wa.Width, (int)(400 * zoom)); Bounds = new Rectangle(wa.Right - w, wa.Top, w, wa.Height); }
            else Bounds = restoreBounds;
            docked = !docked;
        }

        static Color Hex(string h) { return ColorTranslator.FromHtml(h); }
        static Color Mix(Color a, Color b, float t) { t = Math.Max(0, Math.Min(1, t)); return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t)); }
        static Color TempColor(float? c) { if (!c.HasValue) return Dim; return c < 60 ? Cool : c < 80 ? Mix(Cool, Warm, (c.Value - 60) / 20f) : Mix(Warm, Hot, (c.Value - 80) / 12f); }
        static string N(float? v, string fmt = "0") { return v.HasValue ? v.Value.ToString(fmt) : "–"; }

        // ================================================================ Skalierung

        Size View { get { return new Size((int)(ClientSize.Width / zoom), (int)(ClientSize.Height / zoom)); } }
        Point Logical(Point p) { return new Point((int)(p.X / zoom), (int)(p.Y / zoom)); }

        void UpdateZoom()
        {
            uint dpi = 0;
            try { dpi = Native.GetDpiForWindow(Handle); } catch (EntryPointNotFoundException) { }   // vor Windows 10 1607
            float z = dpi > 0 ? dpi / 96f : 1f;
            if (z == zoom) return;
            FreeFonts();
            zoom = z;
            Func<string, float, FontStyle, Font> f = (name, pt, st) => new Font(name, pt * 96f / 72f * z, st, GraphicsUnit.Pixel);
            fTitle = f("Segoe UI Semibold", 8.5f, FontStyle.Regular); fBody = f("Segoe UI", 9f, FontStyle.Regular); fBold = f("Segoe UI Semibold", 9.5f, FontStyle.Regular);
            fBig = f("Segoe UI Semibold", 18f, FontStyle.Regular); fNumS = f("Consolas", 9f, FontStyle.Regular); fNumM = f("Consolas", 11f, FontStyle.Bold);
        }

        void FreeFonts() { foreach (var f in new[] { fTitle, fBody, fBold, fBig, fNumS, fNumM }) if (f != null) f.Dispose(); }

        protected override void Dispose(bool disposing) { if (disposing) FreeFonts(); base.Dispose(disposing); }

        // TextRenderer (GDI) kennt die Skalierung des Graphics-Objekts nicht -> hier umrechnen.
        Rectangle Dev(Rectangle r) { return Rectangle.Round(new RectangleF(r.X * zoom, r.Y * zoom, r.Width * zoom, r.Height * zoom)); }
        void Txt(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags flags = TextFormatFlags.Default) { TextRenderer.DrawText(g, s, f, Dev(r), c, flags | TextFormatFlags.NoPrefix); }
        void Txt(Graphics g, string s, Font f, Point p, Color c) { TextRenderer.DrawText(g, s, f, new Point((int)(p.X * zoom), (int)(p.Y * zoom)), c, TextFormatFlags.NoPrefix); }
        Size Measure(string s, Font f) { var z = TextRenderer.MeasureText(s, f); return new Size((int)Math.Ceiling(z.Width / zoom), (int)Math.Ceiling(z.Height / zoom)); }

        // ================================================================ Layout

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            UpdateZoom();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Bg);
            g.ScaleTransform(zoom, zoom);
            killBtn = dockBtn = benchBtn = settingsBtn = Rectangle.Empty;
            LoadMeasure();
            if (View.Width < 760) PaintNarrow(g); else PaintWide(g);
        }

        void PaintWide(Graphics g)
        {
            int m = 16, gap = 12, W = View.Width, H = View.Height;
            int y = m;
            DrawHeader(g, new Rectangle(m, y, W - 2 * m, 40), false); y += 44;
            DrawRules(g, new Rectangle(m, y, W - 2 * m, 40), false); y += 40 + gap;

            int mainH = Math.Max(300, (int)((H - y - m) * 0.52));
            int pcW = Math.Min((int)(mainH * 1.25), (int)((W - 2 * m) * 0.5));
            DrawPc(g, new Rectangle(m, y, pcW, mainH));
            var right = new Rectangle(m + pcW + gap, y, W - 2 * m - pcW - gap, mainH);
            bool showBench = app.Bench.Running || app.Bench.HasResult;
            bool showMeasure = !showBench && measure != null && measure.Count > 0;
            int mw = showBench || showMeasure ? Math.Max(260, right.Width / 2 - gap / 2) : 0;
            DrawTemps(g, new Rectangle(right.X, right.Y, right.Width - (mw > 0 ? mw + gap : 0), right.Height));
            if (showBench) DrawBench(g, new Rectangle(right.Right - mw, right.Y, mw, right.Height));
            else if (showMeasure) DrawMeasure(g, new Rectangle(right.Right - mw, right.Y, mw, right.Height));
            y += mainH + gap;

            DrawGroups(g, new Rectangle(m, y, W - 2 * m, H - y - m), false);
        }

        // Schmal (z. B. ~540 px neben einem anderen Fenster): alles untereinander, Balken statt Diagramme.
        // Temperaturen, Lüfter und Benchmark haben feste Höhen; das PC-Modell bekommt den Rest (oder entfällt, wenn zu wenig Platz).
        void PaintNarrow(Graphics g)
        {
            int m = 10, gap = 8, W = View.Width, H = View.Height, w = W - 2 * m;
            int y = m;
            DrawHeader(g, new Rectangle(m, y, w, 40), true); y += 44;
            y = DrawRules(g, new Rectangle(m, y, w, 0), w < 480) + gap;   // ab 480 px nebeneinander, spart ~80 px

            var groups = app.Groups.Where(x => x.Demands.Count > 0 || x.Percent.HasValue).ToList();
            const int row = 30;
            int tempsH = 36 + Math.Max(1, app.Temps.Count) * row;
            int fansH = groups.Count > 0 ? 36 + groups.Count * row : 0;
            bool bench = app.Bench.Running || app.Bench.HasResult;
            int benchH = bench ? BenchHeight() : 0;
            int rest = H - m - y - tempsH - fansH - benchH - gap * ((fansH > 0 ? 1 : 0) + (bench ? 1 : 0) + 1);
            bool pc = rest >= 300;   // darunter wird das Modell unleserlich; Temperaturen + Lüfter stehen ja als Balken da
            if (pc)
            {
                int pcH = Math.Min(rest, (int)(w * 0.8));
                DrawPc(g, new Rectangle(m, y, w, pcH)); y += pcH + gap;
            }
            DrawTemps(g, new Rectangle(m, y, w, tempsH)); y += tempsH + gap;
            if (fansH > 0) { DrawGroupBars(g, new Rectangle(m, y, w, fansH), groups, !pc); y += fansH + gap; }
            if (bench) DrawBench(g, new Rectangle(m, y, w, Math.Max(benchH, H - m - y)));
        }

        Rectangle PanelBox(Graphics g, Rectangle r, string title)
        {
            using (var p = Round(r, 8)) using (var b = new SolidBrush(Panel)) using (var pen = new Pen(Line)) { g.FillPath(b, p); g.DrawPath(pen, p); }
            if (title != null) Txt(g, title.ToUpperInvariant(), fTitle, new Rectangle(r.X + 12, r.Y + 8, r.Width - 24, 16), Muted, TextFormatFlags.EndEllipsis);
            return new Rectangle(r.X + 12, r.Y + (title != null ? 28 : 10), r.Width - 24, r.Height - (title != null ? 36 : 20));
        }

        // ================================================================ Kopf + Hardware

        void DrawHeader(Graphics g, Rectangle r, bool narrow)
        {
            int idx = app.ActiveIndex;
            Profile p = idx >= 0 ? app.Profiles[idx] : null;
            using (var b = new SolidBrush(p != null ? p.Color : Muted)) g.FillEllipse(b, r.X, r.Y + 8, 18, 18);
            string name = p != null ? p.Name : Power.Name(Power.Active());
            Txt(g, name, fBig, new Rectangle(r.X + 26, r.Y, r.Width - 250, 34), Ink, TextFormatFlags.EndEllipsis);

            // Benchmark-Knopf (Start / Stop)
            benchBtn = new Rectangle(r.Right - 84 - 126, r.Y + 4, 92, 26);
            bool run = app.Bench.Running;
            using (var path = Round(benchBtn, 4))
            {
                using (var b = new SolidBrush(run ? Hex("#8B1E1E") : Mix(Panel, Good, 0.15f))) g.FillPath(b, path);
                using (var pen = new Pen(run ? Hot : Line)) g.DrawPath(pen, path);
            }
            Txt(g, run ? L.T("■ Stopp", "■ Stop") : "▶ Benchmark", fBold, benchBtn, run ? Color.White : Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            // Andock-Knopf
            dockBtn = new Rectangle(r.Right - 30, r.Y + 4, 28, 26);
            using (var pen = new Pen(Muted, 1.5f))
            {
                g.DrawRectangle(pen, dockBtn.X + 6, dockBtn.Y + 6, 16, 14);
                using (var b = new SolidBrush(docked ? Ink : Muted)) g.FillRectangle(b, dockBtn.X + 16, dockBtn.Y + 6, 6, 14);
            }
            Txt(g, DateTime.Now.ToString("HH:mm"), fNumS, new Point(r.Right - 106, r.Y + 10), Muted);

            settingsBtn = new Rectangle(r.Right - 60, r.Y + 4, 28, 26);
            Gear(g, new PointF(settingsBtn.X + 14, settingsBtn.Y + 13), Muted);

            if (!narrow)
            {
                string hw = HwLine();
                var hs = Measure(name, fBig);
                Txt(g, hw, fBody, new Rectangle(r.X + 40 + hs.Width, r.Y + 12, r.Width - hs.Width - 270, 18), Muted, TextFormatFlags.EndEllipsis);
            }
        }

        static void Gear(Graphics g, PointF c, Color col)
        {
            using (var pen = new Pen(col, 2.2f)) g.DrawEllipse(pen, c.X - 4.5f, c.Y - 4.5f, 9, 9);
            using (var pen = new Pen(col, 2.6f))
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    g.DrawLine(pen, c.X + (float)Math.Cos(a) * 5.5f, c.Y + (float)Math.Sin(a) * 5.5f, c.X + (float)Math.Cos(a) * 8f, c.Y + (float)Math.Sin(a) * 8f);
                }
        }

        static string HwLine()
        {
            var parts = new List<string>();
            if (HardwareInfo.Cpu.Length > 0) parts.Add(HardwareInfo.Cpu);
            if (HardwareInfo.Gpu.Length > 0) parts.Add(HardwareInfo.Gpu.Replace("AMD ", "").Replace("NVIDIA ", "") + (HardwareInfo.GpuVendor.Length > 0 ? " (" + HardwareInfo.GpuVendor + ")" : ""));
            if (HardwareInfo.Board.Length > 0) parts.Add(HardwareInfo.Board);
            if (HardwareInfo.Ram.Length > 0) parts.Add(HardwareInfo.Ram);
            return string.Join("  ·  ", parts.ToArray());
        }

        // ================================================================ Regeln 1-2-3

        int DrawRules(Graphics g, Rectangle r, bool vertical)
        {
            var a = app.Auto;
            AutoState[] order = { AutoState.Game, AutoState.Idle, AutoState.Desktop };
            int chipH = 34, gap = 8;
            int chipW = vertical ? r.Width : (r.Width - 2 * gap) / 3;
            int y = r.Y;
            for (int i = 0; i < 3; i++)
            {
                var st = order[i];
                var box = vertical ? new Rectangle(r.X, y, r.Width, chipH) : new Rectangle(r.X + i * (chipW + gap), r.Y, chipW, chipH);
                bool active = a.S.Enabled && a.State == st;
                int pIdx = a.ProfileFor(st);
                Color pc = pIdx >= 0 && pIdx < app.Profiles.Count ? app.Profiles[pIdx].Color : Muted;
                using (var path = Round(box, 6))
                {
                    using (var b = new SolidBrush(active ? Mix(Panel, pc, 0.22f) : Panel)) g.FillPath(b, path);
                    using (var pen = new Pen(active ? pc : Line, active ? 2f : 1f)) g.DrawPath(pen, path);
                }
                using (var b = new SolidBrush(active ? pc : Dim)) g.FillEllipse(b, box.X + 8, box.Y + 8, 18, 18);
                Txt(g, (i + 1).ToString(), fTitle, new Rectangle(box.X + 8, box.Y + 8, 18, 18), active ? Bg : Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                Txt(g, Automation.StateName(st), fBold, new Point(box.X + 32, box.Y + 8), active ? Ink : Muted);
                int tx = box.X + 32 + Measure(Automation.StateName(st), fBold).Width + 8;
                int right = box.Right - 10;

                if (st == AutoState.Game && a.Game != null)
                {
                    killBtn = new Rectangle(box.Right - 92, box.Y + 5, 84, box.Height - 10);
                    using (var path = Round(killBtn, 4)) using (var b = new SolidBrush(Hex("#8B1E1E"))) g.FillPath(b, path);
                    Txt(g, L.T("■ Beenden", "■ Quit"), fBold, killBtn, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    right = killBtn.X - 6;
                    Txt(g, a.Game, fBody, new Rectangle(tx, box.Y + 9, right - tx, 18), Ink, TextFormatFlags.EndEllipsis);
                }
                else if (st == AutoState.Idle)
                {
                    double frac = Math.Min(1, a.Idle.TotalMinutes / Math.Max(1, a.S.IdleMinutes));
                    string t = ((int)a.Idle.TotalMinutes) + ":" + a.Idle.Seconds.ToString("00") + "/" + a.S.IdleMinutes;
                    int tw = Measure(t, fNumS).Width;
                    var bar = new Rectangle(tx, box.Y + 14, Math.Max(10, right - tx - tw - 6), 6);
                    using (var b = new SolidBrush(Line)) g.FillRectangle(b, bar);
                    using (var b = new SolidBrush(frac >= 1 ? pc : Muted)) g.FillRectangle(b, bar.X, bar.Y, (int)(bar.Width * frac), bar.Height);
                    Txt(g, t, fNumS, new Point(right - tw, box.Y + 10), Muted);
                }
                else if (active && a.ManualOverride)
                    Txt(g, L.T("manuell", "manual"), fBody, new Point(tx, box.Y + 9), Warm);
                y += chipH + gap;
            }
            return vertical ? y - gap : r.Y + chipH;
        }

        // ================================================================ PC-Modell

        void DrawPc(Graphics g, Rectangle r)
        {
            Rectangle c = PanelBox(g, r, L.T("Luftstrom", "Airflow"));
            var groups = app.Groups;
            // Gehäuse (Seitenansicht: hinten links, vorne rechts)
            int legendRows = (int)Math.Ceiling(groups.Count(x => x.Case) / 2.0);
            int legendH = legendRows * 18 + 22;
            var cas = new Rectangle(c.X + 26, c.Y + 22, c.Width - 52, c.Height - 22 - legendH - 26);
            using (var pen = new Pen(Muted, 2f)) using (var path = Round(cas, 10)) g.DrawPath(pen, path);
            float fr = Math.Max(11, Math.Min(cas.Width, cas.Height) / 11f);   // Lüfterradius

            // Wärmequellen
            var cpuR = new RectangleF(cas.X + cas.Width * 0.2f, cas.Y + cas.Height * 0.28f, cas.Width * 0.26f, cas.Height * 0.2f);
            var gpuR = new RectangleF(cas.X + cas.Width * 0.1f, cas.Y + cas.Height * 0.58f, cas.Width * 0.6f, cas.Height * 0.12f);
            var last = app.Samples.Count > 0 ? app.Samples[app.Samples.Count - 1] : null;
            HeatBlock(g, cpuR, "CPU", app.CpuTemp, last != null ? last.Cpu : null);
            HeatBlock(g, gpuR, "GPU", app.GpuHotspot ?? app.GpuTemp, last != null ? last.Gpu : null);

            // Lüfter: alle Gruppen einer Position teilen sich deren Kante, gleichmäßig verteilt.
            // Seitenansicht: hinten = links, vorne = rechts; "Seite" = Seitenwand (vorne-innen dargestellt).
            foreach (var edge in groups.Where(x => x.Case).GroupBy(x => x.Pos))
            {
                FanPos pos = edge.Key;
                PointF a, b, outward;
                switch (pos)
                {
                    case FanPos.Oben: a = new PointF(cas.X + cas.Width * 0.12f, cas.Y); b = new PointF(cas.X + cas.Width * 0.88f, cas.Y); outward = new PointF(0, -1); break;
                    case FanPos.Unten: a = new PointF(cas.X + cas.Width * 0.12f, cas.Bottom); b = new PointF(cas.X + cas.Width * 0.88f, cas.Bottom); outward = new PointF(0, 1); break;
                    case FanPos.Hinten: a = new PointF(cas.X, cas.Y + cas.Height * 0.12f); b = new PointF(cas.X, cas.Y + cas.Height * (edge.Sum(x => x.Count) > 2 ? 0.88f : 0.5f)); outward = new PointF(-1, 0); break;
                    case FanPos.Vorne: a = new PointF(cas.Right, cas.Y + cas.Height * 0.12f); b = new PointF(cas.Right, cas.Y + cas.Height * 0.88f); outward = new PointF(1, 0); break;
                    default: a = new PointF(cas.X + cas.Width * (groups.Any(x => x.Pos == FanPos.Vorne) ? 0.78f : 0.86f), cas.Y + cas.Height * 0.12f); b = new PointF(a.X, cas.Y + cas.Height * 0.88f); outward = new PointF(1, 0); break;
                }
                int slots = edge.Sum(x => x.Count), k = 0;
                float segLen = (float)Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                float rad = Math.Min(fr, segLen / slots / 2.3f);
                foreach (var grp in edge)
                {
                    var pts = new List<PointF>();
                    for (int i = 0; i < grp.Count; i++, k++)
                    {
                        float t = (k + 0.5f) / slots;
                        pts.Add(new PointF(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
                    }
                    if (grp.Radiator && pts.Count > 0)   // Radiator-Körper hinter den Lüftern
                    {
                        var first = pts[0]; var lastP = pts[pts.Count - 1];
                        var body = RectangleF.FromLTRB(Math.Min(first.X, lastP.X) - rad * 1.1f, Math.Min(first.Y, lastP.Y) - rad * 1.1f, Math.Max(first.X, lastP.X) + rad * 1.1f, Math.Max(first.Y, lastP.Y) + rad * 1.1f);
                        using (var path = Round(Rectangle.Round(body), 4)) using (var br = new SolidBrush(Mix(Panel, Cool, 0.18f))) using (var pen = new Pen(Cool, 1f)) { g.FillPath(br, path); g.DrawPath(pen, path); }
                    }
                    PointF dir = grp.Intake ? new PointF(-outward.X, -outward.Y) : outward;
                    foreach (var pt in pts) Fan(g, pt, rad, grp, dir, true);
                }
            }
            foreach (var grp in groups.Where(x => !x.Case))
            {
                var pt = grp.Pos == FanPos.Cpu ? new PointF(cpuR.Right + fr * 0.9f, cpuR.Y + cpuR.Height / 2) : new PointF(gpuR.X + gpuR.Width * 0.5f, gpuR.Bottom + fr * 0.9f);
                Fan(g, pt, fr * 0.8f, grp, new PointF(0, -1), false);
            }

            // Legende: Gruppe · Richtung · Drehzahl (im Kreis steht nur die %-Zahl)
            int li = 0, colW = c.Width / 2, ly0 = cas.Bottom + (int)fr + 24;
            foreach (var grp in groups.Where(x => x.Case))
            {
                int lx = c.X + (li % 2) * colW, ly = ly0 + (li / 2) * 18;
                string arrow = grp.Intake ? "→ " : "← ";
                Txt(g, arrow + grp.Label + (grp.Count > 1 ? " " + grp.Count + "×" : ""), fBody, new Point(lx, ly), grp.Intake ? Air : Muted);
                Txt(g, N(grp.Rpm) + " rpm", fNumS, new Rectangle(lx, ly + 1, colW - 8, 16), Ink, TextFormatFlags.Right);
                li++;
            }

            // Druckanzeige
            double inA = groups.Where(x => x.Case && x.Intake).Sum(x => (x.Rpm ?? 0) * x.Count);
            double outA = groups.Where(x => x.Case && !x.Intake).Sum(x => (x.Rpm ?? 0) * x.Count);
            if (inA + outA > 0)
            {
                double ratio = outA > 0 ? inA / outA : 9;
                string txt = ratio > 1.05 ? L.T("Überdruck", "Positive pressure") : ratio < 0.95 ? L.T("Unterdruck", "Negative pressure") : L.T("ausgeglichen", "balanced");
                Color col = ratio > 1.05 ? Good : ratio < 0.95 ? Warm : Muted;
                string s = txt + "  " + L.T("rein", "in") + " " + (inA / 1000).ToString("0.0") + "k : " + L.T("raus", "out") + " " + (outA / 1000).ToString("0.0") + "k rpm";
                Txt(g, s, fBold, new Rectangle(c.X, cas.Bottom + (int)fr + 4, c.Width, 18), col, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
            }
            if (!app.Live.Fresh)
                Txt(g, L.T("Keine Board-Sensoren (WattSensors-Plugin mit LiveDaten=1 in FanControl nötig)", "No board sensors (needs WattSensors plugin with LiveDaten=1)"),
                    fBody, new Rectangle(c.X, c.Y - 2, c.Width, 18), Warm, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
        }

        void HeatBlock(Graphics g, RectangleF r, string label, float? temp, float? watts)
        {
            Color col = TempColor(temp);
            using (var path = Round(Rectangle.Round(r), 6))
            {
                using (var b = new SolidBrush(Mix(Panel, col, 0.25f))) g.FillPath(b, path);
                using (var pen = new Pen(col, 1.5f)) g.DrawPath(pen, path);
            }
            string t = label + "  " + N(temp) + " °C";
            string w = N(watts) + " W";
            if (r.Height < 36)   // zu flach für zwei Zeilen
            {
                Txt(g, t + "  ·  " + w, fBold, Rectangle.Round(r), Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }
            Txt(g, t, fBold, Rectangle.Round(new RectangleF(r.X, r.Y + r.Height / 2 - 17, r.Width, 18)), Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
            Txt(g, w, fNumS, Rectangle.Round(new RectangleF(r.X, r.Y + r.Height / 2 + 1, r.Width, 16)), Muted, TextFormatFlags.HorizontalCenter);
        }

        void Fan(Graphics g, PointF p, float rad, FanGroup grp, PointF dir, bool arrow)
        {
            float pct = grp.Percent ?? 0;
            Color col = grp.Percent.HasValue ? Mix(Air, Warm, (pct - 40) / 60f) : Dim;
            var rect = new RectangleF(p.X - rad, p.Y - rad, rad * 2, rad * 2);
            using (var b = new SolidBrush(Bg)) g.FillEllipse(b, rect);
            using (var pen = new Pen(Line, 3f)) g.DrawEllipse(pen, rect);
            if (grp.Percent.HasValue) using (var pen = new Pen(col, 3f)) g.DrawArc(pen, rect, -90, 360f * pct / 100f);
            Txt(g, N(grp.Percent), fTitle, Rectangle.Round(rect), Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            // Luftpfeil (Länge ~ Drehzahl)
            if (arrow && grp.Percent.HasValue)
            {
                // Pfeil beginnt am Kreisrand, damit die Zahl lesbar bleibt
                float len = rad * (0.4f + 0.9f * pct / 100f);
                float sx = p.X + dir.X * (rad + 3), sy = p.Y + dir.Y * (rad + 3);
                using (var pen = new Pen(Color.FromArgb(200, col), 2f) { EndCap = LineCap.ArrowAnchor })
                    g.DrawLine(pen, sx, sy, sx + dir.X * len, sy + dir.Y * len);
            }
        }

        // ================================================================ Temperaturen (Balken wie bei den Lüftern)

        // Farbe nach Abstand zur Warnschwelle, relativ zum Skalenbereich des Sensors (Gehäuseluft hat eine engere Skala als die CPU):
        // mehr als 25 % der Skala darunter = kühl, dann Übergang nach warm, an der Schwelle rot.
        static Color WarnColor(float v, float warn, float range)
        {
            float a = range * 0.25f, b = a * 0.4f, d = warn - v;
            return d > a ? Cool : d > b ? Mix(Cool, Warm, (a - d) / (a - b)) : Mix(Warm, Hot, (b - d) / b);
        }

        void DrawTemps(Graphics g, Rectangle r)
        {
            var rows = app.Temps;
            Rectangle c = PanelBox(g, r, L.T("Temperaturen · Balken = jetzt, Strich = Max 10 min", "Temperatures · bar = now, tick = 10-min max"));
            if (rows.Count == 0)
            {
                Txt(g, L.T("Keine Temperatursensoren.", "No temperature sensors."), fBody, c.Location, Dim);
                return;
            }
            int rowH = Math.Max(26, Math.Min(40, c.Height / rows.Count));
            int labelW = Math.Min(118, c.Width / 3), y = c.Y;
            DateTime since = DateTime.Now.AddMinutes(-10);
            foreach (var t in rows)
            {
                if (y + rowH > c.Bottom + 4) break;
                float v = t.Value ?? t.Lo;
                Color col = WarnColor(v, t.Warn, t.Hi - t.Lo);
                Txt(g, t.Label, fBold, new Rectangle(c.X, y + 2, labelW, 18), Ink, TextFormatFlags.EndEllipsis);
                if (t.Sub != null) Txt(g, t.Sub, fNumS, new Rectangle(c.X, y + 17, labelW, 14), Muted, TextFormatFlags.EndEllipsis);
                var bar = new Rectangle(c.X + labelW, y + 6, c.Width - labelW - 44, 12);
                Func<float, float> X = x => bar.X + bar.Width * Math.Max(0, Math.Min(1, (x - t.Lo) / (t.Hi - t.Lo)));
                using (var b = new SolidBrush(Line)) g.FillRectangle(b, bar);
                using (var b = new SolidBrush(col)) g.FillRectangle(b, bar.X, bar.Y, X(v) - bar.X, bar.Height);
                // Warnschwelle (rot gestrichelt) und Maximum der letzten 10 min (hell)
                using (var pen = new Pen(Color.FromArgb(200, Hot), 1.5f) { DashStyle = DashStyle.Dot }) g.DrawLine(pen, X(t.Warn), bar.Y - 3, X(t.Warn), bar.Bottom + 3);
                float max = v;
                foreach (var s in app.Samples) { float? x; if (s.T >= since && s.Temps.TryGetValue(t.Key, out x) && x.HasValue && x.Value > max) max = x.Value; }
                if (max > v + 0.5f) using (var pen = new Pen(Ink, 2f)) g.DrawLine(pen, X(max), bar.Y - 4, X(max), bar.Bottom + 4);
                Txt(g, N(t.Value) + "°", fNumM, new Rectangle(bar.Right + 2, y + 2, 42, 18), col, TextFormatFlags.Right);
                y += rowH;
            }
        }

        // ================================================================ Benchmark

        int BenchHeight()
        {
            var b = app.Bench;
            int n = b.Phases.Count(p => p.Key != "cool" && (b.Running || p.Avg.Count > 0));
            return 36 + (b.Running ? 22 : 0) + n * 34 + 18;
        }

        // Pro Phase zwei Balken: CPU-Temperatur und GPU-Hotspot (Mittel der letzten Minute), dazu Watt.
        // Heller Strich = Maximum der Phase, grauer Strich = vorheriger Benchmark (Vorher/Nachher).
        void DrawBench(Graphics g, Rectangle r)
        {
            var b = app.Bench;
            string title;
            if (b.Running)
            {
                var cur = b.Current;
                title = L.T("Benchmark läuft · ", "Benchmark running · ") + (cur != null ? cur.Name : "") + " · " + b.Profile;
            }
            else title = "Benchmark · " + b.Finished.ToString("dd.MM. HH:mm") + " · " + b.Profile;
            Rectangle c = PanelBox(g, r, title);
            int y = c.Y;
            if (b.Running)
            {
                var cur = b.Current;
                int el = b.ElapsedSeconds, tot = Math.Max(1, b.TotalSeconds);
                string tt = (el / 60) + ":" + (el % 60).ToString("00") + " / " + (tot / 60) + ":" + (tot % 60).ToString("00");
                int tw = Measure(tt, fNumS).Width;
                var pb = new Rectangle(c.X, y + 5, c.Width - tw - 8, 6);
                using (var br = new SolidBrush(Line)) g.FillRectangle(br, pb);
                using (var br = new SolidBrush(Good)) g.FillRectangle(br, pb.X, pb.Y, pb.Width * Math.Min(1f, el / (float)tot), pb.Height);
                Txt(g, tt, fNumS, new Point(c.Right - tw, y), Muted);
                y += 22;
            }
            int labelW = Math.Min(118, c.Width / 3);
            float lo = 30, hi = 110;
            foreach (var p in b.Phases)
            {
                if (p.Key == "cool" || y + 34 > c.Bottom + 4) continue;
                bool live = b.Running && p == b.Current;
                if (live) p.Compute();
                if (p.Avg.Count == 0 && b.Running) { Txt(g, p.Name, fBold, new Point(c.X, y + 2), Dim); y += 34; continue; }
                if (p.Avg.Count == 0) continue;
                Txt(g, (live ? "▶ " : "") + p.Name, fBold, new Rectangle(c.X, y + 1, labelW, 18), live ? Good : Ink, TextFormatFlags.EndEllipsis);
                Txt(g, N(p.A("cpuW")) + " / " + N(p.A("gpuW")) + " W", fNumS, new Rectangle(c.X, y + 17, labelW, 14), Muted, TextFormatFlags.EndEllipsis);
                BenchPhase prev = b.Previous != null ? b.Previous.FirstOrDefault(x => x.Key == p.Key) : null;
                string[] keys = { "cpuC", "gpuHot" };
                float[] warn = { 90, 100 };
                for (int i = 0; i < 2; i++)
                {
                    var bar = new Rectangle(c.X + labelW, y + 4 + i * 12, c.Width - labelW - 92, 8);
                    Func<float, float> X = x => bar.X + bar.Width * Math.Max(0, Math.Min(1, (x - lo) / (hi - lo)));
                    float? v = p.A(keys[i]);
                    using (var br = new SolidBrush(Line)) g.FillRectangle(br, bar);
                    if (v.HasValue) using (var br = new SolidBrush(WarnColor(v.Value, warn[i], hi - lo))) g.FillRectangle(br, bar.X, bar.Y, X(v.Value) - bar.X, bar.Height);
                    float? mx = p.M(keys[i]);
                    if (mx.HasValue) using (var pen = new Pen(Ink, 1.5f)) g.DrawLine(pen, X(mx.Value), bar.Y - 2, X(mx.Value), bar.Bottom + 2);
                    float? pv = prev != null ? prev.A(keys[i]) : null;
                    if (pv.HasValue) using (var pen = new Pen(Muted, 2f)) g.DrawLine(pen, X(pv.Value), bar.Y - 3, X(pv.Value), bar.Bottom + 3);
                }
                string vals = p.Hot ? L.T("zu heiß", "too hot") : N(p.A("cpuC")) + "° / " + N(p.A("gpuHot")) + "°";
                Txt(g, vals, fNumS, new Rectangle(c.Right - 88, y + 6, 88, 16), p.Hot ? Hot : Ink, TextFormatFlags.Right);
                y += 34;
            }
            string foot = b.Error != null ? "⚠ " + b.Error
                : L.T("oben CPU, unten GPU-Hotspot · hell = Max · grau = vorher", "top CPU, bottom GPU hotspot · light = max · grey = before");
            if (y + 16 <= c.Bottom + 6)
                Txt(g, foot, fBody, new Rectangle(c.X, y, c.Width, 16), b.Error != null ? Warm : Dim, TextFormatFlags.EndEllipsis);
        }

        // ================================================================ Lüftergruppen: Kurven überlagert

        void DrawGroups(Graphics g, Rectangle r, bool compact)
        {
            var groups = app.Groups.Where(x => x.Demands.Count > 0 || x.Percent.HasValue).ToList();
            if (groups.Count == 0)
            {
                Rectangle c0 = PanelBox(g, r, L.T("Lüfterkurven", "Fan curves"));
                Txt(g, L.T("Keine FanControl-Konfiguration geladen.", "No FanControl configuration loaded."), fBody, c0.Location, Dim);
                return;
            }
            if (compact || r.Height < 170) { DrawGroupBars(g, r, groups); return; }
            int cols = Math.Min(groups.Count, Math.Max(1, r.Width / 260));
            int rows = (int)Math.Ceiling(groups.Count / (double)cols);
            int gap = 12, cw = (r.Width - (cols - 1) * gap) / cols, ch = (r.Height - (rows - 1) * gap) / rows;
            for (int i = 0; i < groups.Count; i++)
                DrawGroupChart(g, new Rectangle(r.X + (i % cols) * (cw + gap), r.Y + (i / cols) * (ch + gap), cw, ch), groups[i]);
        }

        // Verlauf 10 min: jede Einzelkurve dünn, tatsächliche Drehzahl dick. Die aktuell höchste Kurve ist markiert.
        void DrawGroupChart(Graphics g, Rectangle r, FanGroup grp)
        {
            string head = grp.Label + (grp.Count > 1 ? " · " + grp.Count + "×" : "") + (grp.Case ? (grp.Intake ? L.T(" · rein", " · in") : L.T(" · raus", " · out")) : "") + (grp.Mix == MixKind.Average ? L.T(" · Ø der Kurven", " · avg of curves") : "");
            Rectangle c = PanelBox(g, r, head);
            var legendH = Math.Min(grp.Demands.Count, 4) * 16 + 4;
            var plot = new Rectangle(c.X + 26, c.Y + 2, c.Width - 26, Math.Max(30, c.Height - legendH - 6));
            using (var pen = new Pen(Line) { DashStyle = DashStyle.Dot })
                foreach (int pct in new[] { 0, 50, 100 })
                {
                    int y = plot.Bottom - plot.Height * pct / 100;
                    g.DrawLine(pen, plot.X, y, plot.Right, y);
                    Txt(g, pct.ToString(), fNumS, new Rectangle(c.X - 4, y - 7, 26, 14), Dim, TextFormatFlags.Right);
                }
            DateTime t1 = DateTime.Now, t0 = t1.AddMinutes(-10);
            var s = app.Samples.Where(x => x.T >= t0).ToList();
            Func<DateTime, float> X = t => plot.X + (float)((t - t0).TotalSeconds / 600.0 * plot.Width);
            Func<float, float> Y = v => plot.Bottom - Math.Max(0, Math.Min(100, v)) / 100f * plot.Height;

            for (int i = 0; i < grp.Demands.Count; i++)
            {
                string key = grp.Id + "/" + grp.Demands[i].Key.Name;
                Color col = Series[i % Series.Length];
                Line_(g, s, x => { float? v; return x.Demand.TryGetValue(key, out v) ? v : null; }, X, Y, Color.FromArgb(170, col), 1.4f);
            }
            Line_(g, s, x => { float? v; return x.Fan.TryGetValue(grp.Id, out v) ? v : null; }, X, Y, Ink, 2.6f);

            // Legende: die vier höchsten Kurven; die bestimmende fett + ◀
            int ly = plot.Bottom + 6;
            foreach (int i in Enumerable.Range(0, grp.Demands.Count).OrderByDescending(k => grp.Demands[k].Value ?? -1).Take(4))
            {
                var d = grp.Demands[i];
                Color col = Series[i % Series.Length];
                bool win = grp.Decides(d.Value);
                using (var b = new SolidBrush(col)) g.FillRectangle(b, c.X, ly + 6, 10, 3);
                Txt(g, d.Key.Name, win ? fBold : fBody, new Rectangle(c.X + 14, ly, c.Width - 70, 16), win ? Ink : Muted, TextFormatFlags.EndEllipsis);
                Txt(g, N(d.Value) + " %" + (win ? " ◀" : ""), fNumS, new Rectangle(c.Right - 60, ly + 1, 60, 16), win ? Ink : Muted, TextFormatFlags.Right);
                ly += 16;
            }
            string actual = N(grp.Percent) + " %";
            var asz = Measure(actual, fNumM);
            Txt(g, actual, fNumM, new Point(r.Right - 12 - asz.Width, r.Y + 6), Ink);
        }

        static void Line_(Graphics g, List<Sample> s, Func<Sample, float?> v, Func<DateTime, float> X, Func<float, float> Y, Color c, float w)
        {
            var pts = new List<PointF>();
            using (var pen = new Pen(c, w) { LineJoin = LineJoin.Round })
            {
                foreach (var x in s)
                {
                    float? val = v(x);
                    if (!val.HasValue) { if (pts.Count > 1) g.DrawLines(pen, pts.ToArray()); pts.Clear(); continue; }
                    pts.Add(new PointF(X(x.T), Y(val.Value)));
                }
                if (pts.Count > 1) g.DrawLines(pen, pts.ToArray());
            }
        }

        // Kompakt: pro Gruppe ein Balken (tatsächlich), darauf Markierungen für jede Einzelkurve.
        void DrawGroupBars(Graphics g, Rectangle r, List<FanGroup> groups, bool withPressure = false)
        {
            Rectangle c = PanelBox(g, r, L.T("Lüfter · Balken = Ist, Striche = Kurven", "Fans · bar = actual, ticks = curves"));
            if (withPressure)   // PC-Modell ausgeblendet: Luftdruck rechts in die Titelzeile
            {
                double inA = app.Groups.Where(x => x.Case && x.Intake).Sum(x => (x.Rpm ?? 0) * x.Count);
                double outA = app.Groups.Where(x => x.Case && !x.Intake).Sum(x => (x.Rpm ?? 0) * x.Count);
                if (inA + outA > 0)
                {
                    double ratio = outA > 0 ? inA / outA : 9;
                    string s = (ratio > 1.05 ? L.T("Überdruck", "Positive") : ratio < 0.95 ? L.T("Unterdruck", "Negative") : L.T("ausgeglichen", "balanced"))
                               + " " + (inA / 1000).ToString("0.0") + "k:" + (outA / 1000).ToString("0.0") + "k";
                    Txt(g, s, fTitle, new Rectangle(r.X + 12, r.Y + 8, r.Width - 24, 16), ratio > 1.05 ? Good : ratio < 0.95 ? Warm : Muted, TextFormatFlags.Right);
                }
            }
            int rowH = Math.Max(28, Math.Min(40, c.Height / Math.Max(1, groups.Count)));
            int labelW = 86, y = c.Y;
            foreach (var grp in groups)
            {
                if (y + rowH > c.Bottom + 4) break;
                Txt(g, grp.Label, fBold, new Rectangle(c.X, y + 2, labelW, 18), Ink, TextFormatFlags.EndEllipsis);
                Txt(g, N(grp.Rpm) + " rpm", fNumS, new Point(c.X, y + 17), Muted);
                var bar = new Rectangle(c.X + labelW, y + 6, c.Width - labelW - 44, 12);
                using (var b = new SolidBrush(Line)) g.FillRectangle(b, bar);
                float pct = grp.Percent ?? 0;
                using (var b = new SolidBrush(Mix(Air, Warm, (pct - 40) / 60f))) g.FillRectangle(b, bar.X, bar.Y, bar.Width * pct / 100f, bar.Height);
                for (int i = 0; i < grp.Demands.Count; i++)
                {
                    var d = grp.Demands[i];
                    if (!d.Value.HasValue) continue;
                    float x = bar.X + bar.Width * Math.Max(0, Math.Min(100, d.Value.Value)) / 100f;
                    bool win = grp.Decides(d.Value);
                    using (var pen = new Pen(Series[i % Series.Length], win ? 3f : 2f)) g.DrawLine(pen, x, bar.Y - 4, x, bar.Bottom + 4);
                }
                Txt(g, N(grp.Percent) + "%", fNumS, new Rectangle(bar.Right + 4, y + 4, 40, 16), Ink, TextFormatFlags.Right);
                y += rowH;
            }
        }

        // ================================================================ Messung (aus der Optimier-Session)

        void LoadMeasure()
        {
            try
            {
                var fi = new FileInfo(app.MeasurePath);
                if (!fi.Exists) { measure = null; return; }
                if (fi.LastWriteTime == measureStamp) return;
                measureStamp = fi.LastWriteTime;
                var js = new System.Web.Script.Serialization.JavaScriptSerializer();
                var root = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(fi.FullName));
                var list = new List<MeasureStep>();
                object steps;
                if (root.TryGetValue("schritte", out steps) && steps is System.Collections.ArrayList)
                    foreach (Dictionary<string, object> d in (System.Collections.ArrayList)steps)
                        list.Add(new MeasureStep
                        {
                            Name = Convert.ToString(d["schritt"]),
                            CpuFan = Convert.ToInt32(d["cpuFan"]), CaseFan = Convert.ToInt32(d["caseFan"]),
                            C = d.ContainsKey("cpuPkgC") && d["cpuPkgC"] != null ? (double?)Convert.ToDouble(d["cpuPkgC"]) : null,
                            W = d.ContainsKey("cpuW") && d["cpuW"] != null ? (double?)Convert.ToDouble(d["cpuW"]) : null,
                            Hot = d.ContainsKey("zuHeiss") && Convert.ToBoolean(d["zuHeiss"])
                        });
                if (root.TryGetValue("profiltests", out steps) && steps is System.Collections.ArrayList)
                    foreach (Dictionary<string, object> d in (System.Collections.ArrayList)steps)
                    {
                        Func<string, double> D = k => d.ContainsKey(k) && d[k] != null ? Convert.ToDouble(d[k]) : 0;
                        double caseLo = new[] { D("seite"), D("hinten"), D("oben") }.Min(), caseHi = new[] { D("seite"), D("hinten"), D("oben") }.Max();
                        list.Add(new MeasureStep
                        {
                            Profile = true, Name = Path.GetFileNameWithoutExtension(Convert.ToString(d["profil"])),
                            Sub = "CPU " + D("cpuFan").ToString("0") + "% · " + L.T("Geh. ", "Case ") + caseLo.ToString("0") + "–" + caseHi.ToString("0") + "%",
                            C = D("cpuPkgC"), W = D("cpuW"), Hot = d.ContainsKey("zuHeiss") && Convert.ToBoolean(d["zuHeiss"])
                        });
                    }
                measure = list;
            }
            catch { measure = null; }
        }

        // Balken: CPU-Temperatur je Lüfterstufe. Achse fest 40-100 °C, damit Unterschiede ehrlich aussehen.
        void DrawMeasure(Graphics g, Rectangle r)
        {
            double w = measure.Where(x => x.W.HasValue).Select(x => x.W.Value).DefaultIfEmpty(0).Average();
            Rectangle c = PanelBox(g, r, L.T("Gemessen · CPU bei ", "Measured · CPU at ") + w.ToString("0") + " W");
            var rows = measure.OrderBy(x => x.Profile).ThenBy(x => x.CaseFan).ThenBy(x => x.CpuFan).ToList();
            int rowH = Math.Min(34, (c.Height - 20) / Math.Max(1, rows.Count));
            int labelW = 112, y = c.Y;
            float lo = 40, hi = 100;
            var axis = new Rectangle(c.X + labelW, c.Y, c.Width - labelW - 50, rows.Count * rowH);
            foreach (var x in rows)
            {
                if (x.Profile)
                {
                    Txt(g, "▶ " + x.Name, fBold, new Rectangle(c.X, y + 2, labelW, 16), Good, TextFormatFlags.EndEllipsis);
                    Txt(g, x.Sub, fNumS, new Rectangle(c.X, y + 17, labelW + 60, 14), Muted, TextFormatFlags.EndEllipsis);
                }
                else
                {
                    Txt(g, "CPU " + x.CpuFan + "%", fBold, new Point(c.X, y + 2), Ink);
                    Txt(g, L.T("Gehäuse ", "Case ") + x.CaseFan + "%", fNumS, new Point(c.X, y + 17), Muted);
                }
                var bar = new Rectangle(axis.X, y + 7, axis.Width, 14);
                using (var b = new SolidBrush(Line)) g.FillRectangle(b, bar);
                float v = x.Hot ? hi : (float)(x.C ?? lo);
                float f = (v - lo) / (hi - lo);
                using (var b = new SolidBrush(x.Hot ? Hot : TempColor(v))) g.FillRectangle(b, bar.X, bar.Y, bar.Width * Math.Max(0, Math.Min(1, f)), bar.Height);
                Txt(g, x.Hot ? "≥ 90 °C" : v.ToString("0") + " °C", fNumS, new Rectangle(bar.Right + 4, y + 6, 50, 16), Ink);
                y += rowH;
            }
            // Achse
            for (int t = 40; t <= 100; t += 20)
            {
                int x = axis.X + (int)(axis.Width * (t - lo) / (hi - lo));
                Txt(g, t.ToString(), fNumS, new Point(x - 8, y + 2), Dim);
            }
        }

        static GraphicsPath Round(Rectangle r, int rad)
        {
            var p = new GraphicsPath();
            int d = Math.Max(1, rad * 2);
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
