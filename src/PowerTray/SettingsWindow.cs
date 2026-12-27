// Einstellungsfenster: alles, wofür man sonst die PowerTray.ini von Hand bearbeiten müsste, plus Statusprüfung.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace PowerTray
{
    class SettingsWindow : Form
    {
        /// <summary>Eintrag einer Auswahlliste: angezeigter Text und gespeicherter Wert.</summary>
        class Choice
        {
            public string Text { get; set; }
            public string Value { get; set; }
            public Choice(string text, string value) { Text = text; Value = value; }
            public override string ToString() { return Text; }
        }

        readonly TrayApp app;
        readonly IniFile ini;
        readonly TabControl tabs = new TabControl { Dock = DockStyle.Fill };
        readonly TabPage statusPage;
        readonly DataGridView gridProfiles, gridFans;
        readonly CheckBox autoOn, watchdog, autostart, dashStart;
        readonly ComboBox cmbGame, cmbIdle, cmbDesktop;
        readonly NumericUpDown idleMin;
        readonly TextBox gameExes, steamIgnore, fcExe, fcFolder;
        readonly Dictionary<string, ComboBox> sensors = new Dictionary<string, ComboBox>();
        readonly ListView statusList;
        readonly bool autostartWas;
        List<Check> checks = new List<Check>();

        public SettingsWindow(TrayApp app)
        {
            this.app = app;
            ini = IniFile.Load(app.IniPath);
            Font = SystemFonts.MessageBoxFont;
            base.Text = L.T("PowerTray - Einstellungen", "PowerTray - Settings");
            Icon = Icon.ExtractAssociatedIcon(app.ExePath);
            StartPosition = FormStartPosition.CenterScreen;
            int u = Font.Height;                       // Maßeinheit: Zeilenhöhe, damit alles mit der Bildschirmskalierung wächst
            ClientSize = new Size(u * 52, u * 34);
            MinimumSize = new Size(u * 42, u * 26);

            // ---- Profile
            gridProfiles = Grid();
            gridProfiles.Columns.Add(TextCol(L.T("Name", "Name"), 22));
            gridProfiles.Columns.Add(ComboCol(L.T("Energieplan", "Power plan"), 34, Power.List().Select(p => new Choice(p.Value, p.Key.ToString()))
                .Concat(app.Profiles.Select(p => new Choice(L.T("(fehlt) ", "(missing) ") + p.Plan, p.Plan.ToString())))));
            gridProfiles.Columns.Add(ComboCol(L.T("Lüfterprofil (FanControl)", "Fan profile (FanControl)"), 32, new[] { new Choice(L.T("– Lüfter nicht umschalten –", "– don't switch fans –"), "") }
                .Concat(app.Fc.Configs().Select(c => new Choice(Path.GetFileNameWithoutExtension(c), c)))
                .Concat(app.Profiles.Where(p => p.FanConfig.Length > 0).Select(p => new Choice(Path.GetFileNameWithoutExtension(p.FanConfig) + L.T(" (fehlt noch)", " (missing)"), p.FanConfig)))));
            gridProfiles.Columns.Add(new DataGridViewButtonColumn { HeaderText = L.T("Farbe", "Color"), FillWeight = 12, FlatStyle = FlatStyle.Flat });
            foreach (var p in app.Profiles) AddProfileRow(p.Name, p.Plan.ToString(), p.FanConfig, p.Color);
            gridProfiles.CellContentClick += (s, e) => { if (e.RowIndex >= 0 && e.ColumnIndex == 3) PickColor(gridProfiles.Rows[e.RowIndex]); };
            AddTab(L.T("Profile", "Profiles"), L.T("Von leise (oben) nach schnell (unten). Mausrad über dem Tray-Icon blättert durch diese Liste.", "From quiet (top) to fast (bottom). Scrolling over the tray icon steps through this list."),
                gridProfiles, Bar(Button(L.T("Hinzufügen", "Add"), AddProfile), Button(L.T("Entfernen", "Remove"), delegate { RemoveRow(gridProfiles); }),
                                  Button(L.T("Nach oben", "Move up"), delegate { MoveRow(gridProfiles, -1); }), Button(L.T("Nach unten", "Move down"), delegate { MoveRow(gridProfiles, 1); })));

            // ---- Automatik
            var t = Table();
            autoOn = Row(t, new CheckBox { Text = L.T("Profil automatisch wählen", "Choose the profile automatically"), Checked = app.Auto.S.Enabled, AutoSize = true });
            cmbGame = Row(t, L.T("Wenn ein Spiel läuft", "When a game is running"), Combo());
            cmbIdle = Row(t, L.T("Wenn niemand am PC ist", "When nobody is at the PC"), Combo());
            idleMin = Row(t, L.T("… nach so vielen Minuten ohne Eingabe", "… after this many minutes without input"), new NumericUpDown { Minimum = 1, Maximum = 600, Value = Math.Min(600, app.Auto.S.IdleMinutes), Width = u * 5 });
            cmbDesktop = Row(t, L.T("Sonst", "Otherwise"), Combo());
            gameExes = Row(t, L.T("Weitere Spiele (Programmnamen, mit Komma)", "More games (program names, comma-separated)"), new TextBox { Text = string.Join(", ", app.Auto.S.GameExes) });
            Row(t, "", Button(L.T("Laufendes Programm hinzufügen …", "Add a running program …"), PickProgram));
            steamIgnore = Row(t, L.T("Steam-Apps, die kein Spiel sind (AppID)", "Steam apps that aren't games (AppID)"), new TextBox { Text = string.Join(", ", app.Auto.S.SteamIgnore.Select(x => x.ToString()).ToArray()) });
            AddTab(L.T("Automatik", "Automation"), L.T("Steam-Spiele und Vollbild-Spiele erkennt PowerTray selbst. Von Hand gewählte Profile gelten bis zum nächsten Wechsel.", "Steam games and fullscreen games are detected automatically. A profile chosen by hand stays until the next change."), t);
            FillProfileCombos();
            Select(cmbGame, app.Auto.S.GameProfile); Select(cmbIdle, app.Auto.S.IdleProfile); Select(cmbDesktop, app.Auto.S.DesktopProfile);
            // Namen könnten auf dem Profile-Reiter geändert worden sein
            tabs.Selecting += delegate { gridProfiles.EndEdit(); FillProfileCombos(); };

            // ---- Lüfter
            gridFans = Grid();
            var nick = app.FanCfg.Controls.Where(c => !string.IsNullOrEmpty(c.NickName)).Select(c => c.NickName).Concat(app.Groups.Select(g => g.NickName)).Distinct(StringComparer.OrdinalIgnoreCase);
            gridFans.Columns.Add(ComboCol(L.T("Lüfter in FanControl", "Fan in FanControl"), 38, nick.Select(n => new Choice(n, n))));
            gridFans.Columns.Add(ComboCol(L.T("Sitzt", "Position"), 20, CaseLayout.Keys.Select(k => new Choice(CaseLayout.Label((FanPos)Array.IndexOf(CaseLayout.Keys, k)), k))));
            gridFans.Columns.Add(TextCol(L.T("Anzahl", "Count"), 10));
            gridFans.Columns.Add(ComboCol(L.T("Richtung", "Direction"), 20, new[] { new Choice(L.T("üblich", "usual"), ""), new Choice(L.T("bläst rein", "intake"), "rein"), new Choice(L.T("bläst raus", "exhaust"), "raus") }));
            gridFans.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = L.T("AIO-Radiator", "AIO radiator"), FillWeight = 14 });
            foreach (var g in app.Groups) gridFans.Rows.Add(g.NickName, CaseLayout.Keys[(int)g.Pos], g.Count.ToString(), g.Dir.HasValue ? (g.Dir.Value ? "rein" : "raus") : "", g.Radiator);
            var st = Table();
            AddSensor(st, "CpuTemp", L.T("CPU-Temperatur", "CPU temperature"), app.CpuTemp.HasValue ? L.T("automatisch", "automatic") : L.T("automatisch (nichts gefunden)", "automatic (none found)"));
            AddSensor(st, "Gehaeuseluft", L.T("Gehäuseluft", "Case air"), "–");
            AddSensor(st, "VRM", L.T("Spannungswandler", "VRM"), "–");
            AddSensor(st, "Chipsatz", L.T("Chipsatz", "Chipset"), "–");
            st.Dock = DockStyle.Bottom; st.AutoSize = true;
            AddTab(L.T("Lüfter & Sensoren", "Fans & sensors"), L.T("Nur für die Anzeige im Dashboard: Welcher Lüfter sitzt wo, und welcher Board-Sensor misst was? Gesteuert werden die Lüfter von FanControl.", "Only for the dashboard: which fan sits where and which board sensor measures what? FanControl does the actual control."),
                gridFans, Bar(Button(L.T("Hinzufügen", "Add"), delegate { AddFan(); }), Button(L.T("Entfernen", "Remove"), delegate { RemoveRow(gridFans); })), st);

            // ---- Allgemein
            t = Table();
            autostartWas = Autostart.IsOn();
            autostart = Row(t, new CheckBox { Text = L.T("PowerTray mit Windows starten", "Start PowerTray with Windows"), Checked = autostartWas, AutoSize = true });
            dashStart = Row(t, new CheckBox { Text = L.T("Dashboard beim Start öffnen", "Open the dashboard on start"), Checked = app.Cfg.DashboardOnStart, AutoSize = true });
            watchdog = Row(t, new CheckBox { Text = L.T("FanControl neu starten, wenn es sich beendet", "Restart FanControl when it exits"), Checked = app.Cfg.Watchdog, AutoSize = true });
            fcExe = Row(t, L.T("FanControl.exe (leer = selbst suchen, aus = nicht benutzen)", "FanControl.exe (empty = find it, off = don't use it)"), new TextBox { Text = app.Cfg.FanControlExe });
            Row(t, "", Button(L.T("Auswählen …", "Browse …"), delegate { using (var d = new OpenFileDialog { Filter = "FanControl.exe|FanControl.exe" }) if (d.ShowDialog(this) == DialogResult.OK) fcExe.Text = d.FileName; }));
            fcFolder = Row(t, L.T("Ordner der Lüfterprofile (leer = selbst suchen)", "Fan profile folder (empty = find it)"), new TextBox { Text = app.Cfg.FanConfigFolder });
            Row(t, "", Button(L.T("Auswählen …", "Browse …"), delegate { using (var d = new FolderBrowserDialog { SelectedPath = fcFolder.Text }) if (d.ShowDialog(this) == DialogResult.OK) fcFolder.Text = d.SelectedPath; }));
            Row(t, L.T("Für Fortgeschrittene", "Advanced"), Bar(Button(L.T("INI-Datei", "INI file"), delegate { Open(app.IniPath); }), Button(L.T("Protokoll", "Log"), delegate { Open(Log.FilePath); }),
                Button(L.T("Windows-Energieoptionen", "Windows power options"), delegate { Process.Start("control.exe", "powercfg.cpl"); })));
            AddTab(L.T("Allgemein", "General"), null, t);

            // ---- Status
            statusList = new ListView { View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None, Dock = DockStyle.Fill, ShowItemToolTips = true, BorderStyle = BorderStyle.None };
            statusList.Columns.Add("", u * 13); statusList.Columns.Add("", u * 36);
            statusList.Resize += delegate { statusList.Columns[1].Width = Math.Max(u * 10, statusList.ClientSize.Width - statusList.Columns[0].Width); };
            var detail = new Label { Dock = DockStyle.Bottom, Height = u * 4, Padding = new Padding(0, u / 3, 0, 0) };
            statusList.SelectedIndexChanged += delegate { detail.Text = statusList.SelectedItems.Count > 0 ? statusList.SelectedItems[0].SubItems[1].Text : ""; };
            statusPage = AddTab("Status", L.T("Prüft die ganze Kette von Windows über FanControl bis zu den Sensoren. Zeile anklicken für den vollen Text.", "Checks the whole chain from Windows through FanControl to the sensors. Click a line for the full text."), statusList, detail,
                Bar(Button(L.T("Neu prüfen", "Check again"), RefreshStatus), Button(L.T("Bericht kopieren", "Copy report"), delegate { try { Clipboard.SetText(Status.AsText(checks)); } catch (Exception ex) { Log.Error("Zwischenablage", ex); } })));
            tabs.SelectedIndexChanged += delegate { if (tabs.SelectedTab == statusPage) RefreshStatus(); };

            var ok = Button(L.T("Speichern", "Save"), delegate { if (Save()) Close(); });
            var cancel = Button(L.T("Abbrechen", "Cancel"), Close);
            var buttons = Bar(cancel, ok);
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.Padding = new Padding(u / 2);
            Controls.Add(tabs);
            Controls.Add(buttons);
            AcceptButton = ok; CancelButton = cancel;
        }

        public void ShowStatus() { if (tabs.SelectedTab == statusPage) RefreshStatus(); else tabs.SelectedTab = statusPage; }

        void RefreshStatus()
        {
            checks = Status.Run(app);
            statusList.BeginUpdate();
            statusList.Items.Clear();
            foreach (var c in checks)
            {
                var it = new ListViewItem((c.Level == Level.Ok ? "✓  " : c.Level == Level.Info ? "•  " : "⚠  ") + c.Title) { ToolTipText = c.Text };
                it.ForeColor = c.Level == Level.Warn ? Color.Firebrick : c.Level == Level.Ok ? Color.FromArgb(20, 110, 50) : SystemColors.ControlText;
                it.SubItems.Add(c.Text);
                statusList.Items.Add(it);
            }
            statusList.EndUpdate();
        }

        // ---------- Speichern ----------

        List<Profile> ReadProfiles()
        {
            var list = new List<Profile>();
            foreach (DataGridViewRow r in gridProfiles.Rows)
            {
                Guid plan;
                if (!Guid.TryParse(Convert.ToString(r.Cells[1].Value), out plan)) continue;
                string name = Convert.ToString(r.Cells[0].Value).Trim();
                list.Add(new Profile { Name = name.Length > 0 ? name : Power.Name(plan), Plan = plan, FanConfig = Convert.ToString(r.Cells[2].Value), Color = r.Cells[3].Style.BackColor });
            }
            return list;
        }

        bool Save()
        {
            gridProfiles.EndEdit(); gridFans.EndEdit();
            var profiles = ReadProfiles();
            var twice = profiles.GroupBy(p => p.Plan).FirstOrDefault(g => g.Count() > 1);
            if (profiles.Count == 0 || twice != null)
            {
                tabs.SelectedIndex = 0;
                MessageBox.Show(this, twice == null ? L.T("Mindestens ein Profil mit Energieplan ist nötig.", "At least one profile with a power plan is needed.")
                    : L.T("Jedes Profil braucht einen eigenen Energieplan, sonst kann PowerTray sie nicht unterscheiden. Doppelt: ", "Each profile needs its own power plan, otherwise PowerTray cannot tell them apart. Used twice: ") + string.Join(", ", twice.Select(p => p.Name).ToArray()),
                    "PowerTray", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            bool saved = app.EditIni(f =>
            {
                Settings.WriteProfiles(f, profiles);
                f.Set("Automatik", "Aktiv", autoOn.Checked ? "1" : "0");
                f.Set("Automatik", "IdleMinuten", ((int)idleMin.Value).ToString());
                f.Set("Automatik", "ProfilSpiel", (cmbGame.SelectedIndex).ToString());
                f.Set("Automatik", "ProfilIdle", (cmbIdle.SelectedIndex).ToString());
                f.Set("Automatik", "ProfilDesktop", (cmbDesktop.SelectedIndex).ToString());
                f.Set("Automatik", "SpielExe", gameExes.Text.Trim());
                f.Set("Automatik", "SteamIgnorieren", steamIgnore.Text.Trim().Length > 0 ? steamIgnore.Text.Trim() : "0");
                f.Set("Allgemein", "FanControlExe", fcExe.Text.Trim());
                f.Set("Allgemein", "FanConfigFolder", fcFolder.Text.Trim());
                f.Set("Allgemein", "FanControlWaechter", watchdog.Checked ? "1" : "0");
                f.Set("Allgemein", "DashboardBeimStart", dashStart.Checked ? "1" : "0");
                foreach (var kv in sensors) { var c = kv.Value.SelectedItem as Choice; if (c != null && (c.Value.Length > 0 || f.Get("Sensoren", kv.Key, "").Length > 0)) f.Set("Sensoren", kv.Key, c.Value); }
                WriteFans(f);
            }, true);
            if (saved && autostart.Checked != autostartWas)
            {
                string err = Autostart.Set(autostart.Checked, app.ExePath);
                if (err != null) MessageBox.Show(this, L.T("Autostart nicht geändert: ", "Autostart not changed: ") + err, "PowerTray", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return saved;
        }

        void WriteFans(IniFile f)
        {
            var rows = gridFans.Rows.Cast<DataGridViewRow>().Where(r => !string.IsNullOrEmpty(Convert.ToString(r.Cells[0].Value)) && !string.IsNullOrEmpty(Convert.ToString(r.Cells[1].Value))).ToList();
            var old = f.Section("Gehaeuse");
            var keep = new HashSet<string>(rows.Select((r, i) => "Luefter" + (i + 1)), StringComparer.OrdinalIgnoreCase);
            if (old != null) foreach (string k in old.Keys.Where(k => !keep.Contains(k)).ToList()) f.Remove("Gehaeuse", k);
            for (int i = 0; i < rows.Count; i++)
            {
                var c = rows[i].Cells;
                int n;
                if (!int.TryParse(Convert.ToString(c[2].Value), out n) || n < 1) n = 1;
                bool rad = c[4].Value is bool && (bool)c[4].Value;
                string v = Convert.ToString(c[1].Value) + "|" + Convert.ToString(c[0].Value) + "|" + n + "|" + Convert.ToString(c[3].Value) + (rad ? "|Radiator" : "");
                f.Set("Gehaeuse", "Luefter" + (i + 1), v.TrimEnd('|'));
            }
        }

        // ---------- Profile ----------

        void AddProfileRow(string name, string plan, string fan, Color color)
        {
            int i = gridProfiles.Rows.Add(name, plan, fan, "");
            SetColor(gridProfiles.Rows[i], color);
        }

        static void SetColor(DataGridViewRow r, Color c) { r.Cells[3].Style.BackColor = r.Cells[3].Style.SelectionBackColor = c; }

        void AddProfile()
        {
            if (gridProfiles.Rows.Count >= Settings.MaxProfiles) return;
            var used = new HashSet<Guid>(ReadProfiles().Select(p => p.Plan));
            var free = Power.List().Where(p => !used.Contains(p.Key)).ToList();
            if (free.Count == 0)
            {
                MessageBox.Show(this, L.T("Alle Energiepläne sind schon vergeben. In den Windows-Energieoptionen (Reiter Allgemein) einen neuen Plan anlegen.", "All power plans are taken. Create a new one in the Windows power options (General tab)."), "PowerTray", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            AddProfileRow(free[0].Value, free[0].Key.ToString(), "", Color.SteelBlue);
        }

        void PickColor(DataGridViewRow r)
        {
            using (var d = new ColorDialog { Color = r.Cells[3].Style.BackColor, FullOpen = true })
                if (d.ShowDialog(this) == DialogResult.OK) SetColor(r, d.Color);
        }

        // Automatik-Listen folgen der Profiltabelle; gemerkt wird die Position (0 = nichts tun).
        void FillProfileCombos()
        {
            foreach (var c in new[] { cmbGame, cmbIdle, cmbDesktop })
            {
                int sel = c.SelectedIndex;
                c.Items.Clear();
                c.Items.Add(L.T("– nichts ändern –", "– leave as is –"));
                foreach (DataGridViewRow r in gridProfiles.Rows) c.Items.Add(Convert.ToString(r.Cells[0].Value));
                Select(c, sel);
            }
        }

        static void Select(ComboBox c, int index) { c.SelectedIndex = index >= 0 && index < c.Items.Count ? index : 0; }

        void PickProgram()
        {
            var menu = new ContextMenuStrip();
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    string title = "", name = p.ProcessName;
                    try { if (p.MainWindowHandle != IntPtr.Zero) title = p.MainWindowTitle; } catch { }
                    if (title.Length == 0) continue;
                    menu.Items.Add((title.Length > 50 ? title.Substring(0, 50) + "…" : title).Replace("&", "&&") + "   (" + name + ")", null,
                        delegate { gameExes.Text = gameExes.Text.Trim().Length == 0 ? name : gameExes.Text.Trim().TrimEnd(',') + ", " + name; });
                }
            menu.Closed += delegate { BeginInvoke((MethodInvoker)menu.Dispose); };
            menu.Show(Cursor.Position);
        }

        // ---------- Lüfter und Sensoren ----------

        void AddFan()
        {
            var col = (DataGridViewComboBoxColumn)gridFans.Columns[0];
            if (col.Items.Count == 0)
            {
                MessageBox.Show(this, L.T("Noch kein Lüfterprofil geladen. FanControl einrichten und dem aktiven Profil eine Konfiguration zuordnen.", "No fan profile loaded yet. Set up FanControl and assign a configuration to the active profile."), "PowerTray", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var used = gridFans.Rows.Cast<DataGridViewRow>().Select(r => Convert.ToString(r.Cells[0].Value)).ToList();
            var free = col.Items.Cast<Choice>().FirstOrDefault(c => !used.Contains(c.Value)) ?? (Choice)col.Items[0];
            gridFans.Rows.Add(free.Value, "Vorne", "1", "", false);
        }

        void AddSensor(TableLayoutPanel t, string key, string label, string none)
        {
            var c = Combo();
            string cur = ini.Get("Sensoren", key, "");
            c.Items.Add(new Choice(none, ""));
            foreach (var s in app.Live.Sensors.Values.Where(s => s.Kind == "Temperature" && s.Name.IndexOf("Distance", StringComparison.OrdinalIgnoreCase) < 0))
                c.Items.Add(new Choice(s.Name + "  ·  " + s.Value.ToString("0") + " °C  ·  " + s.Id, LiveData.ToFanControlId(s.Id)));
            int sel = c.Items.Cast<Choice>().ToList().FindIndex(x => x.Value == LiveData.ToFanControlId(cur));
            if (sel < 0) { c.Items.Add(new Choice(cur + L.T("  (gerade nicht lesbar)", "  (not readable right now)"), cur)); sel = c.Items.Count - 1; }
            c.SelectedIndex = sel;
            sensors[key] = Row(t, label, c);
        }

        // ---------- Bausteine ----------

        static void Open(string file) { if (File.Exists(file)) Process.Start("notepad.exe", "\"" + file + "\""); }

        TabPage AddTab(string title, string hint, Control fill, params Control[] below)
        {
            int u = Font.Height;
            var page = new TabPage(title) { Padding = new Padding(u / 2), UseVisualStyleBackColor = true };
            fill.Dock = DockStyle.Fill;
            var table = fill as TableLayoutPanel;
            if (table != null) { table.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); table.RowCount++; }   // leere Zeile nimmt den Restplatz
            page.Controls.Add(fill);
            foreach (var c in below) { if (c.Dock == DockStyle.None || c is FlowLayoutPanel) c.Dock = DockStyle.Bottom; page.Controls.Add(c); }
            if (hint != null) page.Controls.Add(new Label { Text = hint, Dock = DockStyle.Top, Height = u * 5 / 2, ForeColor = SystemColors.GrayText });
            tabs.TabPages.Add(page);
            return page;
        }

        static DataGridView Grid()
        {
            var g = new DataGridView
            {
                AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, EditMode = DataGridViewEditMode.EditOnEnter,
                BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.None, ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
            };
            g.RowTemplate.Height = SystemFonts.MessageBoxFont.Height * 9 / 5;
            g.DataError += (s, e) => { e.ThrowException = false; };
            return g;
        }

        static DataGridViewTextBoxColumn TextCol(string head, int weight) { return new DataGridViewTextBoxColumn { HeaderText = head, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable }; }

        static DataGridViewComboBoxColumn ComboCol(string head, int weight, IEnumerable<Choice> items)
        {
            var c = new DataGridViewComboBoxColumn { HeaderText = head, FillWeight = weight, DisplayMember = "Text", ValueMember = "Value", FlatStyle = FlatStyle.Flat, SortMode = DataGridViewColumnSortMode.NotSortable };
            foreach (var g in items.GroupBy(x => x.Value, StringComparer.OrdinalIgnoreCase)) c.Items.Add(g.First());
            return c;
        }

        static void RemoveRow(DataGridView g) { if (g.CurrentRow != null) g.Rows.Remove(g.CurrentRow); }

        static void MoveRow(DataGridView g, int dir)
        {
            if (g.CurrentRow == null) return;
            int i = g.CurrentRow.Index, to = i + dir;
            if (to < 0 || to >= g.Rows.Count) return;
            g.EndEdit();
            var r = g.Rows[i];
            g.Rows.RemoveAt(i);
            g.Rows.Insert(to, r);
            g.CurrentCell = g.Rows[to].Cells[0];
        }

        static TableLayoutPanel Table()
        {
            var t = new TableLayoutPanel { ColumnCount = 2, AutoScroll = true };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return t;
        }

        static T Row<T>(TableLayoutPanel t, string label, T c) where T : Control
        {
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            int r = t.RowCount++;
            t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 12, 6) }, 0, r);
            if (c is ComboBox || c is TextBox) c.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            t.Controls.Add(c, 1, r);
            return c;
        }

        static T Row<T>(TableLayoutPanel t, T c) where T : Control
        {
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            int r = t.RowCount++;
            c.Margin = new Padding(3, 6, 3, 6);
            t.Controls.Add(c, 0, r);
            t.SetColumnSpan(c, 2);
            return c;
        }

        static ComboBox Combo() { return new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }; }

        static Button Button(string text, MethodInvoker click)
        {
            var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 2, 8, 2) };
            b.Click += delegate { click(); };
            return b;
        }

        static FlowLayoutPanel Bar(params Control[] c)
        {
            var f = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, WrapContents = false };
            f.Controls.AddRange(c);
            return f;
        }
    }
}
