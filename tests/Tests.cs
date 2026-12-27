// Tests ohne Framework: werden mit dem ganzen PowerTray-Quellcode zusammen kompiliert (siehe tests\run.ps1) und laufen in Sekunden.
// Geprüft wird die Logik, bei der ein Fehler still das falsche Profil, falsche Temperaturen oder verlorene Einstellungen bedeutet.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;

namespace PowerTray
{
    static class Tests
    {
        static int failed, passed;

        static void Eq<T>(string what, T expected, T actual)
        {
            if (EqualityComparer<T>.Default.Equals(expected, actual)) { passed++; return; }
            failed++;
            Console.WriteLine("  FEHLER " + what + ": erwartet <" + expected + ">, bekommen <" + actual + ">");
        }

        static readonly Guid Quiet = new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), Balanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), Fast = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

        static int Main()
        {
            Log.Enabled = false;
            foreach (var t in new Action[] { IniKeepsComments, IniSections, SettingsRoundtrip, ProfileNumbersSurviveGaps, DefaultSettings, Curves, FanConfigParsing, FanConfigHalfWritten,
                                             DecidingCurve, LiveSensors, LiveStale, SteamFolders, LogFault, DilutedEmergency, SameConfig, MissingFanControl })
            {
                int before = failed;
                try { t(); } catch (Exception ex) { failed++; Console.WriteLine("  AUSNAHME " + ex); }
                Console.WriteLine((failed == before ? "ok      " : "FEHLER  ") + t.Method.Name);
            }
            Console.WriteLine(passed + " Prüfungen ok, " + failed + " fehlgeschlagen");
            return failed == 0 ? 0 : 1;
        }

        static string Temp(string content)
        {
            string f = Path.GetTempFileName();
            File.WriteAllText(f, content);
            return f;
        }

        // ---------- INI ----------

        static void IniKeepsComments()
        {
            var ini = IniFile.Parse("; Kopf\r\n[A]\r\n; Hinweis\r\nx=1 ; Einheit\r\n\r\n; zu B\r\n[B]\r\ny=2\r\n");
            Eq("Kommentar hinter dem Wert", "1", ini.Get("a", "X", ""));
            ini.Set("A", "x", "5"); ini.Set("A", "neu", "7"); ini.Set("C", "z", "9");
            Eq("Text", "; Kopf\r\n[A]\r\n; Hinweis\r\nx=5\r\nneu=7\r\n\r\n; zu B\r\n[B]\r\ny=2\r\n\r\n[C]\r\nz=9\r\n", ini.ToString());
        }

        static void IniSections()
        {
            var ini = IniFile.Parse("[A]\nx=1\n; zu B\n[B]\ny=2\n");
            Eq("fehlender Abschnitt", true, ini.Section("Z") == null);
            ini.RemoveSection("A");
            Eq("Kommentar des nächsten Abschnitts bleibt", "; zu B\r\n[B]\r\ny=2\r\n", ini.ToString());
            ini.Remove("B", "y");
            Eq("Schlüssel weg", 0, ini.Section("B").Count);

            string f = Temp("alt");
            try { ini.Set("B", "ü", "Größe"); ini.Save(f); Eq("Umlaute überleben Speichern", "Größe", IniFile.Load(f).Get("B", "ü", "")); Eq("keine Reste", false, File.Exists(f + ".tmp")); }
            finally { File.Delete(f); }
        }

        static string Prof(int n, string name, Guid plan) { return "[Profil" + n + "]\nName=" + name + "\nPlan=" + plan + "\nFanConfig=" + name + ".json\nFarbe=#112233\n"; }

        static void SettingsRoundtrip()
        {
            var ini = IniFile.Parse(Prof(1, "Leise", Quiet) + Prof(2, "Mitte", Balanced) + Prof(3, "Schnell", Fast) + "[Automatik]\nSpielExe=a.exe, b.exe\n");
            var s = Settings.From(ini);
            Eq("Farbe", "#112233", Settings.Html(s.Profiles[0].Color));
            Eq("Spiele", "a.exe|b.exe", string.Join("|", s.Auto.GameExes));
            s.Profiles.RemoveAt(0); s.Profiles.Reverse();
            Settings.WriteProfiles(ini, s.Profiles);
            var again = Settings.From(IniFile.Parse(ini.ToString()));
            Eq("Reihenfolge", "Schnell,Mitte", string.Join(",", again.Profiles.Select(p => p.Name).ToArray()));
            Eq("Plan", Fast, again.Profiles[0].Plan);
        }

        static void ProfileNumbersSurviveGaps()
        {
            // Profil 1 ist kaputt: "Spiel = 3" muss trotzdem das Profil aus [Profil3] meinen, nicht das dritte in der Liste.
            var s = Settings.From(IniFile.Parse("[Profil1]\nName=Kaputt\nPlan=keine-guid\n" + Prof(2, "Mitte", Balanced) + Prof(3, "Schnell", Fast) + "[Automatik]\nProfilSpiel=3\nProfilIdle=1\nProfilDesktop=2\n"));
            var a = new Automation { S = s.Auto };
            Eq("Spiel", "Schnell", s.Profiles[a.ProfileFor(AutoState.Game)].Name);
            Eq("Desktop", "Mitte", s.Profiles[a.ProfileFor(AutoState.Desktop)].Name);
            Eq("Leerlauf zeigt ins Leere", -1, a.ProfileFor(AutoState.Idle));
            Eq("0 = nichts ändern", 0, Settings.From(IniFile.Parse(Prof(1, "Leise", Quiet) + "[Automatik]\nProfilSpiel=0\n")).Auto.GameProfile);
        }

        static void DefaultSettings()
        {
            var one = Settings.From(IniFile.Parse(Settings.DefaultIni(new List<KeyValuePair<Guid, string>> { new KeyValuePair<Guid, string>(Balanced, "Ausbalanciert") })));
            Eq("Laptop mit einem Plan", 1, one.Profiles.Count);
            Eq("Spiel-Profil existiert", 1, one.Auto.GameProfile);
            var three = Settings.From(IniFile.Parse(Settings.DefaultIni(new[] { Balanced, Quiet, Fast }.Select(g => new KeyValuePair<Guid, string>(g, "x")).ToList())));
            Eq("Reihenfolge leise -> schnell", Quiet + "," + Balanced + "," + Fast, string.Join(",", three.Profiles.Select(p => p.Plan.ToString()).ToArray()));
            Eq("Spiel -> schnellstes", 3, three.Auto.GameProfile);
            Eq("ganz ohne Pläne", 0, Settings.From(IniFile.Parse(Settings.DefaultIni(new List<KeyValuePair<Guid, string>>()))).Profiles.Count);
        }

        // ---------- Lüfterkurven ----------

        const string Config = "{\"FanControl\":{\"FanCurves\":[" +
            "{\"Name\":\"A\",\"SelectedTempSource\":{\"Identifier\":\"s1\"},\"Points\":[\"60,80\",\"20,20\"]}," +
            "{\"Name\":\"CPU Notfall\",\"SelectedTempSource\":{\"Identifier\":\"s2\"},\"Points\":[\"80,0\",\"90,100\"]}," +
            "{\"Name\":\"Mix\",\"SelectedMixFunction\":2,\"SelectedFanCurves\":[{\"Name\":\"A\"},{\"Name\":\"CPU Notfall\"}]}]," +
            "\"Controls\":[{\"NickName\":\"Fan 1\",\"Identifier\":\"/lpc/x/control/0\",\"Enable\":true,\"SelectedFanCurve\":{\"Name\":\"Mix\"}}]}}";

        static void Curves()
        {
            var c = new FanCurve();
            Eq("ohne Punkte", (float?)null, c.Eval(5));
            c.Points.Add(new[] { 20f, 10f }); c.Points.Add(new[] { 40f, 50f });
            Eq("darunter", (float?)10, c.Eval(0)); Eq("Mitte", (float?)30, c.Eval(30)); Eq("darüber", (float?)50, c.Eval(99));
        }

        static void FanConfigParsing()
        {
            var cfg = new FanConfig();
            cfg.Parse(Config);
            Eq("Punkte sortiert", (float?)50, cfg.Curves["A"].Eval(40));
            Eq("Verrechnung", MixKind.Average, cfg.MixOf("Mix"));
            var d = new List<KeyValuePair<FanCurve, float?>>();
            cfg.Leaves("Mix", id => id == "s1" ? 40f : (float?)null, d);
            Eq("beide Kurven", 2, d.Count);
            Eq("Sensor fehlt -> kein Wert", (float?)null, d[1].Value);
            Eq("Lüfter ohne Groß/Klein", "/lpc/x/control/0", cfg.Control("fan 1").ControlId);
        }

        static void FanConfigHalfWritten()
        {
            string f = Temp(Config);
            try
            {
                var cfg = new FanConfig();
                cfg.Load(f);
                int v = cfg.Version;
                File.WriteAllText(f, Config.Substring(0, 200)); File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(1));
                cfg.Load(f);
                Eq("alter Stand bleibt", 3, cfg.Curves.Count); Eq("Version unverändert", v, cfg.Version);
                File.WriteAllText(f, Config.Replace("\"A\"", "\"B\"")); File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(2));
                cfg.Load(f);
                Eq("danach neu geladen", true, cfg.Curves.ContainsKey("B")); Eq("Version zählt", v + 1, cfg.Version);
            }
            finally { File.Delete(f); }
        }

        static void DecidingCurve()
        {
            var g = new FanGroup();
            g.Demands.Add(new KeyValuePair<FanCurve, float?>(new FanCurve(), 30)); g.Demands.Add(new KeyValuePair<FanCurve, float?>(new FanCurve(), 60)); g.Demands.Add(new KeyValuePair<FanCurve, float?>(new FanCurve(), null));
            g.Mix = MixKind.Max; Eq("Max: 60", true, g.Decides(60)); Eq("Max: 30", false, g.Decides(30));
            g.Mix = MixKind.Min; Eq("Min: 30", true, g.Decides(30));
            g.Mix = MixKind.Average; Eq("Durchschnitt: keine allein", false, g.Decides(60));
            Eq("ohne Wert", false, g.Decides(null));
        }

        static void DilutedEmergency()
        {
            var cfg = new FanConfig();
            cfg.Parse(Config);
            Eq("Durchschnitt mit Notfall", "Mix", string.Join(",", Status.Diluted(cfg).ToArray()));
            cfg.Parse(Config.Replace("\"SelectedMixFunction\":2", "\"SelectedMixFunction\":0"));
            Eq("Maximum ist in Ordnung", 0, Status.Diluted(cfg).Count);
        }

        // ---------- Sensoren ----------

        static string Sensor(string id, string name, string kind, string v) { return "{\"id\":\"" + id + "\",\"n\":\"" + name + "\",\"k\":\"" + kind + "\",\"v\":" + v + "}"; }

        static void LiveSensors()
        {
            var l = new LiveData("gibt es nicht");
            l.Parse("{\"s\":[" + Sensor("/lpc/nct6797d/0/temperature/2", "Temperature #2", "Temperature", "31.5") + "," + Sensor("/intelcpu/0/temperature/0", "CPU Core #1", "Temperature", "70") + "," + Sensor("/intelcpu/0/temperature/10", "CPU Package", "Temperature", "55") + "]}");
            Eq("FanControl-ID", (double?)31.5, l.Get("/lpc/nct6797d/temperature/2"));
            Eq("Intel", (float?)55, l.CpuTemp());
            Eq("Umkehrung", "/lpc/nct6797d/temperature/2", LiveData.ToFanControlId("/lpc/nct6797d/0/temperature/2"));
            l.Parse("{\"s\":[" + Sensor("/amdcpu/0/temperature/2", "Core (Tctl/Tdie)", "Temperature", "61") + "," + Sensor("/amdcpu/0/power/0", "Package", "Power", "88") + "]}");
            Eq("AMD", (float?)61, l.CpuTemp()); Eq("AMD Watt", (float?)88, l.CpuWatts());
            l.Parse("");
            Eq("leere Datei (wird gerade geschrieben) ändert nichts", (float?)61, l.CpuTemp());
        }

        static void LiveStale()
        {
            string f = Temp("{\"s\":[" + Sensor("/intelcpu/0/temperature/10", "CPU Package", "Temperature", "55") + "]}");
            try
            {
                var l = new LiveData(f);
                l.Read(); Eq("frisch", true, l.Fresh);
                File.SetLastWriteTime(f, DateTime.Now.AddMinutes(-5));
                var old = new LiveData(f);
                old.Read(); Eq("5 min alt: nicht frisch", false, old.Fresh); Eq("5 min alt: kein Wert", (float?)null, old.CpuTemp());
            }
            finally { File.Delete(f); }
        }

        // ---------- Sonstiges ----------

        static void SteamFolders()
        {
            string apps, folder;
            Eq("Steam-Pfad", true, SteamLibrary.Split(@"D:\Steam\steamapps\common\Mein Spiel\bin\x.exe", out apps, out folder));
            Eq("Bibliothek", @"D:\Steam\steamapps", apps); Eq("Ordner", "Mein Spiel", folder);
            Eq("anderer Pfad", false, SteamLibrary.Split(@"C:\Windows\x.exe", out apps, out folder)); Eq("null", false, SteamLibrary.Split(null, out apps, out folder));
            var lib = new Dictionary<string, int> { { "wallpaper_engine", 431960 }, { "Spiel", 10 }, { "Anderes", 20 } };
            var ignore = new HashSet<int> { 431960 };
            Eq("Wallpaper Engine nie beenden", false, Automation.IsGameFolder("wallpaper_engine", lib, 0, ignore));
            Eq("laufendes Spiel", true, Automation.IsGameFolder("Spiel", lib, 10, ignore)); Eq("anderes Programm", false, Automation.IsGameFolder("Anderes", lib, 10, ignore));
        }

        static void LogFault()
        {
            const string bad = "27.12.2026 20:00: Open - Close all computer sessions before changing\n";
            Eq("Fehler", "Close all computer sessions before changing", Status.LastFault("x\n" + bad));
            Eq("danach sauber gestartet", (string)null, Status.LastFault(bad + "[WattSensors] LiveBridge: ok\n"));
        }

        static void SameConfig()
        {
            Eq("Pfad egal", true, FanControlClient.Same(@"C:\x\Leise.json", "leise.JSON")); Eq("null", true, FanControlClient.Same(null, "")); Eq("verschieden", false, FanControlClient.Same("a.json", "b.json"));
        }

        static void MissingFanControl()
        {
            int messages = 0;
            var fc = new FanControlClient((t, x, i) => messages++);   // Configure() nie gerufen = kein FanControl gefunden
            Eq("nicht installiert", false, fc.Installed);
            Eq("Umschalten", false, fc.Apply("Leise.json")); Eq("Sync", false, fc.Sync()); fc.Watchdog("Leise.json"); fc.Configs();
            fc.Configure("aus", "");
            Eq("abgeschaltet", false, fc.Installed); Eq("abgeschaltet: Umschalten", false, fc.Apply("Leise.json"));
            Eq("keine Meldungen", 0, messages);
        }
    }
}
