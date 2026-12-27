// Tray-Icon: Balkensymbol, Mausrad, Menü und Meldungen. Dazu die Fernsteuerung durch einen zweiten Programmstart.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PowerTray
{
    partial class TrayApp
    {
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        Font boldFont;
        Icon currentIcon;
        MethodInvoker balloonClick;
        DateTime lastStep = DateTime.MinValue;
        int wheelAccum;

        void InitTray()
        {
            boldFont = new Font(menu.Font, FontStyle.Bold);
            tray.ContextMenuStrip = menu;
            menu.Opening += (s, e) => { BuildMenu(); e.Cancel = false; };   // WinForms bricht sonst ab, weil das Menü beim Öffnen noch leer war
            tray.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                if (mi != null) mi.Invoke(tray, null);
            };
            tray.BalloonTipClicked += delegate { if (balloonClick != null) balloonClick(); };
        }

        void Balloon(string title, string text, ToolTipIcon icon) { Balloon(title, text, icon, null); }

        void Balloon(string title, string text, ToolTipIcon icon, MethodInvoker click)
        {
            balloonClick = click;
            tray.ShowBalloonTip(4000, title, string.IsNullOrEmpty(text) ? " " : text, icon);
        }

        void RefreshIcon()
        {
            int idx = ActiveIndex;
            Icon old = currentIcon;
            currentIcon = DrawIcon(idx);
            tray.Icon = currentIcon;
            if (!tray.Visible) tray.Visible = true;
            if (old != null) { Native.DestroyIcon(old.Handle); old.Dispose(); }

            string tip = "PowerTray: " + (idx >= 0 ? Profiles[idx].Name : Power.Name(Power.Active())) +
                (string.IsNullOrEmpty(Fc.Current) || !Fc.Installed ? "" : L.T("\nLüfter: ", "\nFans: ") + Path.GetFileNameWithoutExtension(Fc.Current)) +
                L.T("\nMausrad = wechseln", "\nScroll = switch");
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        Icon DrawIcon(int idx)
        {
            int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
            using (var bmp = new Bitmap(size, size))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                int n = Math.Max(1, Profiles.Count);
                Color on = idx >= 0 ? Profiles[idx].Color : Color.Gray;
                Color off = Color.FromArgb(110, 128, 128, 128);
                float gap = size / (n > 5 ? 20f : 10f);
                float w = (size - gap * (n + 1)) / n;
                for (int i = 0; i < n; i++)
                {
                    float h = size * (0.35f + 0.6f * (n == 1 ? 1 : (float)i / (n - 1)));
                    var r = new RectangleF(gap + i * (w + gap), size - h - gap / 2, w, h);
                    using (var b = new SolidBrush(i <= idx ? on : off))
                    using (var path = Rounded(r, Math.Min(w, h) / 3))
                        g.FillPath(b, path);
                }
                if (idx < 0)
                    using (var f = new Font("Segoe UI", size * 0.55f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var b = new SolidBrush(Color.White))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString("?", f, b, new RectangleF(0, 0, size, size), sf);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Max(0.5f, rad * 2);
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void OnWheel(int delta)
        {
            wheelAccum += delta;
            if (Math.Abs(wheelAccum) < 120) return;   // Präzisions-Touchpads: erst ab einer vollen Rastung
            int dir = wheelAccum > 0 ? 1 : -1;
            wheelAccum = 0;
            if ((DateTime.Now - lastStep).TotalMilliseconds < 250 || Profiles.Count == 0) return;   // Freilauf-Mausräder bremsen
            lastStep = DateTime.Now;
            int idx = ActiveIndex;
            int next = idx < 0 ? (dir > 0 ? 0 : Profiles.Count - 1) : Math.Max(0, Math.Min(Profiles.Count - 1, idx + dir));
            if (next != idx) ApplyProfile(next);
        }

        // ---------- Menü ----------

        ToolStripMenuItem Item(string text, MethodInvoker click)
        {
            var it = new ToolStripMenuItem(text.Replace("&", "&&"));
            if (click != null) it.Click += delegate { try { click(); } catch (Exception ex) { Log.Error("Menü", ex); Balloon("PowerTray", ex.Message, ToolTipIcon.Error); } };
            else it.Enabled = false;
            return it;
        }

        void BuildMenu()
        {
            // Clear() gibt Einträge und Bilder nicht frei -> GDI-Objekte würden sich mit jedem Öffnen ansammeln
            var old = menu.Items.Cast<ToolStripItem>().ToArray();
            menu.Items.Clear();
            foreach (var o in old) { if (o.Image != null) o.Image.Dispose(); o.Dispose(); }

            Guid active = Power.Active();
            for (int i = 0; i < Profiles.Count; i++)
            {
                Profile p = Profiles[i];
                int idx = i;
                var it = Item(p.Name, delegate { ApplyProfile(idx); });
                it.Checked = p.Plan == active;
                it.Image = Swatch(p.Color, it.Checked);
                if (it.Checked) it.Font = boldFont;
                it.ToolTipText = Power.Name(p.Plan) + (string.IsNullOrEmpty(p.FanConfig) ? "" : " · " + Path.GetFileNameWithoutExtension(p.FanConfig));
                menu.Items.Add(it);
            }
            menu.Items.Add(new ToolStripSeparator());

            var auto = Item(L.T("Automatik", "Automation"), delegate
            {
                bool on = !Auto.S.Enabled;
                EditIni(ini => ini.Set("Automatik", "Aktiv", on ? "1" : "0"), true);
                RunAutomation();
            });
            auto.Checked = Auto.S.Enabled;
            auto.ToolTipText = L.T("Spiel → ", "Game → ") + ProfName(Auto.S.GameProfile) + L.T("\nLeerlauf → ", "\nIdle → ") + ProfName(Auto.S.IdleProfile) + L.T("\nsonst → ", "\nelse → ") + ProfName(Auto.S.DesktopProfile);
            menu.Items.Add(auto);
            if (Auto.Game != null)
            {
                var kill = Item(L.T("Spiel beenden: ", "Quit game: ") + Auto.Game, KillGame);
                kill.ForeColor = Color.Firebrick;
                menu.Items.Add(kill);
            }
            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add(Item("Dashboard", ShowDashboard));
            menu.Items.Add(Bench.Running ? Item(L.T("Benchmark abbrechen", "Stop benchmark"), StopBenchmark)
                                         : Item("Benchmark …", delegate { ShowDashboard(); StartBenchmark(); }));
            if (Fc.Installed) menu.Items.Add(Item(L.T("FanControl öffnen", "Open FanControl"), Fc.OpenWindow));

            var only = Item(L.T("Einzeln umschalten", "Switch separately"), delegate { });
            only.DropDownItems.Add(Item(L.T("Energieplan", "Power plan"), null));
            foreach (var kv in Power.List())
            {
                Guid g = kv.Key;
                var it = Item(kv.Value, delegate { if (Power.SetActive(g)) lastPlan = g; RefreshIcon(); });
                it.Checked = g == active;
                only.DropDownItems.Add(it);
            }
            if (Fc.Installed)
            {
                only.DropDownItems.Add(new ToolStripSeparator());
                only.DropDownItems.Add(Item(L.T("Lüfterprofil", "Fan profile"), null));
                foreach (string c in Fc.Configs())
                {
                    string name = c;
                    var it = Item(Path.GetFileNameWithoutExtension(c), delegate { Fc.Apply(name); RefreshIcon(); });
                    it.Checked = FanControlClient.Same(c, Fc.Current);
                    only.DropDownItems.Add(it);
                }
            }
            menu.Items.Add(only);
            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add(Item(L.T("Einstellungen …", "Settings …"), delegate { ShowSettings(false); }));
            menu.Items.Add(Item(L.T("Status prüfen …", "Check status …"), delegate { ShowSettings(true); }));
            menu.Items.Add(Item(L.T("Beenden", "Exit"), ExitThread));
        }

        string ProfName(int position) { return position >= 1 && position <= Profiles.Count ? Profiles[position - 1].Name : "–"; }

        static Image Swatch(Color c, bool active)
        {
            var bmp = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(bmp))
            using (var b = new SolidBrush(c))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (active) using (var pen = new Pen(c, 1.5f)) g.DrawEllipse(pen, 1, 1, 13, 13);
                g.FillEllipse(b, 4, 4, 7, 7);
            }
            return bmp;
        }

        // ---------- Befehle eines zweiten Programmstarts ----------

        public void OnCommand(string cmd)
        {
            Log.Write("Befehl: " + cmd);
            if (cmd == "dashboard") ShowDashboard();
            else if (cmd == "settings") ShowSettings(false);
            else if (cmd.StartsWith("profile="))
            {
                string n = cmd.Substring(8).Trim();
                int idx = Profiles.FindIndex(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) ApplyProfile(idx);
                else Balloon("PowerTray", L.T("Unbekanntes Profil: ", "Unknown profile: ") + n, ToolTipIcon.Warning);
            }
        }
    }

    /// <summary>Named Pipe pro Anmeldesitzung: reicht Befehle an das laufende PowerTray weiter.</summary>
    static class Remote
    {
        static readonly string PipeName = "PowerTray-" + Process.GetCurrentProcess().SessionId;

        public static void Send(string cmd)
        {
            try
            {
                using (var p = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    p.Connect(3000);
                    byte[] b = Encoding.UTF8.GetBytes(cmd);
                    p.Write(b, 0, b.Length);
                }
            }
            catch (Exception ex) { Log.Error("Befehl senden", ex); }
        }

        public static void Listen(Action<string> onCommand)
        {
            new Thread(delegate()
            {
                while (true)
                    try
                    {
                        using (var p = new NamedPipeServerStream(PipeName, PipeDirection.In, 1))
                        {
                            p.WaitForConnection();
                            byte[] b = new byte[512];
                            int n = p.Read(b, 0, b.Length);
                            if (n > 0) onCommand(Encoding.UTF8.GetString(b, 0, n));
                        }
                    }
                    catch (Exception ex) { Log.Error("Befehl empfangen", ex); Thread.Sleep(2000); }
            }) { IsBackground = true, Name = "Befehle" }.Start();
        }
    }
}
