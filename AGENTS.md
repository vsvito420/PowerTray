# AGENTS.md – Einrichtung von PowerTray durch einen KI-Agenten

Diese Datei richtet sich an KI-Assistenten (Claude Code, Claude Desktop, ChatGPT/Codex, Copilot …), die PowerTray
auf dem Windows-PC eines Nutzers einrichten. Antworte in der Sprache des Nutzers.

## Was das Projekt ist

- **PowerTray** (`src/PowerTray`): Tray-App. Ein Profil = Windows-Energieplan + FanControl-Konfiguration.
  Mausrad über dem Icon wechselt das Profil. Einstellungen: `%LOCALAPPDATA%\Programs\PowerTray\PowerTray.ini`.
- **FanControl.WattSensors** (`src/FanControl.WattSensors`): Plugin für [FanControl](https://getfancontrol.com).
  Stellt CPU-/GPU-Leistung in Watt als „Temperatur“-Sensoren bereit (1 W = 1 °C), damit Lüfter nach Last statt nach Temperatur laufen.
  CPU über den Windows-Energy-Meter (RAPL, Intel und neuere AMD), GPU über AMD ADL oder NVIDIA NVML.
  Konfig: `<FanControl>\Plugins\FanControl.WattSensors.ini`.

Beides funktioniert unabhängig: Ohne FanControl schaltet PowerTray nur Energiepläne.

## Ablauf

Arbeite die Schritte der Reihe nach ab. Frag den Nutzer vor allem, was Software installiert, Systemeinstellungen ändert
oder Lüfter beeinflusst. Kannst du selbst keine Befehle ausführen (reiner Chat), gib dem Nutzer die Befehle einzeln
zum Kopieren und lass dir die Ausgabe zurückgeben.

### 1. Hardware erfassen

```powershell
Get-CimInstance Win32_Processor | Select-Object Name, NumberOfCores, MaxClockSpeed
Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion
powercfg /list
Get-Process FanControl -ErrorAction SilentlyContinue | Select-Object Path
(Get-Counter -ListSet 'Energy Meter' -ErrorAction SilentlyContinue).Counter | Select-Object -First 3
```

Notiere: CPU-Modell und typische Maximalleistung (PL2/PPT), GPU-Modell und Board-Power (TBP), ob FanControl läuft,
welche Energiepläne existieren und ob der Energy Meter verfügbar ist (sonst gibt es keine CPU-Watt-Sensoren).

### 2. Installieren

Aus dem Repo-Ordner (oder dem entpackten Release-ZIP):

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Yes
```

- `-Yes` installiert FanControl per winget, falls es fehlt. Vorher den Nutzer fragen; sonst `-NoFanControl` anhängen.
- Für den Plugin-Ordner unter `Program Files` erscheint eine UAC-Abfrage, die der Nutzer bestätigen muss.
- Fehlt `bin\`, baut der Installer selbst über `build.ps1` (nutzt nur das in Windows enthaltene .NET Framework 4).

### 3. Plugin anpassen

In `FanControl.WattSensors.ini` (im Plugins-Ordner, wird beim ersten FanControl-Start angelegt):

| Schlüssel | Wert |
|---|---|
| `CpuMaxWatt` | Maximale Paketleistung der CPU unter Volllast (z. B. i9-9900K ≈ 200, Ryzen 7 7800X3D ≈ 120, Laptop ≈ 45–90) |
| `GpuMaxWatt` | Board-Power der GPU (z. B. RX 7900 XTX ≈ 400, RTX 4070 ≈ 200) |
| `SmoothingSeconds` | 3 lassen |
| `GpuPowerSensorIndex` | nur AMD: 73 bei RX 7000 (RDNA3), 23 bei älteren. Bei NVIDIA egal. |

Danach FanControl neu starten und prüfen, ob die Sensoren `CPU Package [W]`, `GPU Board [W]` und `CPU+GPU [W]`
plausible Werte zeigen (Leerlauf grob 10–40 W CPU, 10–80 W GPU). Fehlen sie, steht der Grund im FanControl-Log
(`[WattSensors]`).

### 4. Energiepläne und Profile

PowerTray legt beim ersten Start `PowerTray.ini` aus den vorhandenen Plänen an (Energiesparmodus, Ausbalanciert,
Höchstleistung, ggf. Ultimative Leistung). Prüfe die Datei:

- Jede `[ProfilN]`-Sektion braucht eine gültige `Plan=`-GUID aus `powercfg /list`.
- Auf Laptops mit Modern Standby gibt es oft nur „Ausbalanciert“. Dann eigene Pläne anlegen:
  `powercfg -duplicatescheme 381b4222-f694-41f0-9685-ff5bb260df2e` und mit `powercfg /changename <GUID> "Leise"` benennen.
- Optional (nur nach Rückfrage): im leisen Plan den CPU-Turbo abschalten:
  `powercfg /setacvalueindex <GUID> SUB_PROCESSOR PROCTHROTTLEMAX 99` – rückgängig mit `100`.
- Nach Änderungen an der Datei: PowerTray neu starten (`schtasks /Run /TN PowerTray` nach dem Beenden) oder gleich das
  Einstellungsfenster benutzen (`PowerTray.exe --settings`), das speichert und sofort übernimmt.

### 5. Gehäuse-Layout erfassen

PowerTray und die Werkzeuge in `tools\` arbeiten mit jedem Layout. Ziel ist der Abschnitt `[Gehaeuse]` in `PowerTray.ini`:

```ini
[Gehaeuse]
; LuefterN=Position|FanControl-NickName|Anzahl am Anschluss|rein/raus|Radiator
; Positionen: CPU, GPU, Vorne, Oben, Hinten, Unten, Seite  (englisch geht auch: Front, Top, Rear, Bottom, Side)
Luefter1=CPU|Fan #2 CPU|1
Luefter2=Vorne|Fan #6|3|rein
Luefter3=Hinten|Fan #3|1|raus
Luefter4=GPU|Control 1 - AMD Radeon RX 7900 XTX|1
```

Weitere typische Layouts:

| Aufbau | Einträge |
|---|---|
| Klassisch: 3 vorne rein, 1 hinten raus | `Vorne|…|3|rein`, `Hinten|…|1|raus` |
| AIO oben: Radiator saugt aus dem Gehäuse | `Oben|…|3|raus|Radiator`, `Vorne|…|3|rein`, `Hinten|…|1|raus` (kein `CPU`-Eintrag, die Pumpe nicht eintragen) |
| AIO vorne als Zuluft | `Vorne|…|2|rein|Radiator`, `Oben|…|2|raus`, `Hinten|…|1|raus` |
| Boden + Seite rein, oben + hinten raus | `Unten|…|3|rein`, `Seite|…|3|rein`, `Oben|…|3|raus`, `Hinten|…|1|raus` |
| Mehrere Gruppen an einer Position | einfach mehrere `LuefterN` mit derselben Position (z. B. zwei Anschlüsse vorne) |

So kommst du dahin:
1. In FanControl **Auto-Kalibrierung** für alle Lüfter ausführen lassen (macht der Nutzer in der Oberfläche).
2. `tools\Detect-Fans.ps1` ausführen: zeigt, welche Anschlüsse belegt sind (RPM bei 30 % und 100 %).
3. Für jeden belegten Anschluss `tools\Detect-Fans.ps1 -Only "<NickName>"` ausführen und den Nutzer fragen,
   welcher Lüfter gerade laut wurde, wo er sitzt, ob er rein- oder rausbläst und wie viele an diesem Anschluss hängen.
   Bei Unsicherheit über die Richtung: Taschentuch/Papier davorhalten lassen.
4. Den Anschlüssen in FanControl sprechende NickNames geben lassen (optional) und `[Gehaeuse]` schreiben.

### 6. Lüfterprofile erzeugen

`[Sensoren]` in `PowerTray.ini` mit FanControl-Sensor-IDs füllen (IDs stehen in `%ProgramData%\PowerTray\live.json`;
für FanControl das `/0/` nach dem Chipnamen weglassen, z. B. `/lpc/nct6797d/temperature/2`):

```ini
[Sensoren]
CpuTemp=/intelcpu/0/temperature/10                     ; AMD: meist /amdcpu/0/temperature/2 (Tctl/Tdie)
GpuHotspot=ADLX/AMD Radeon RX 7900 XTX/768/temp/Hotspot  ; aus einer in FanControl gespeicherten Kurve ablesen
Gehaeuseluft=/lpc/nct6797d/temperature/2               ; Board-Sensor, der unter CPU-Last kaum steigt (~30-35 °C)
VRM=/lpc/nct6797d/temperature/1                        ; optional: Sensor am Sockel/Spannungswandler, steigt mit CPU-Watt
Chipsatz=/lpc/nct6797d/temperature/5                   ; optional: Chipsatz (unter der Grafikkarte)
```

Board-Sensoren ohne Namen ("Temperature #N") zuordnen: Werte unter Raumtemperatur (z. B. 9-12 °C) sind unbelegte
Eingänge. Unter CPU-Last stark steigend = Sockel/VRM, fast konstant = Gehäuseluft, mit GPU-Last steigend = Chipsatz.
Am sichersten über den Benchmark (6b) prüfen. VRM/Chipsatz erscheinen dann auch als Balken im Dashboard und werden von
`Make-FanProfiles.ps1` genutzt (VRM -> Abluft hinten/oben, Chipsatz -> Zuluft unten/seite).

Dann `tools\Make-FanProfiles.ps1 -WhatIf` (zeigt, welche Gruppe auf welche Quellen reagiert) und ohne `-WhatIf` schreiben.
Das Skript sichert vorher alle Konfigurationen, skaliert die Watt-Achsen auf `CpuMaxWatt`/`GpuMaxWatt` aus der Plugin-ini
und erzeugt pro Lüftergruppe eine Mix-Kurve (Maximum) passend zur Rolle:

| Rolle | reagiert auf |
|---|---|
| CPU-Kühler, AIO-Radiator | CPU-Watt, CPU-Notfall |
| Zuluft unten | GPU-Watt, Gehäuseluft, GPU-Notfall |
| Zuluft vorne/seite/oben | CPU-Watt, GPU-Watt, Gehäuseluft, Notfälle |
| Abluft hinten | CPU-Watt, Gehäuseluft, CPU-Notfall |
| Abluft oben/sonst | CPU-Watt, Gesamt-Watt, Gehäuseluft, Notfälle |

Abluft liegt immer `-Pressure` (6) Prozentpunkte unter Zuluft → Überdruck gegen Staub.
Fehlt ein Sensor in `[Sensoren]`, wird die zugehörige Quelle weggelassen. Lüfter-IDs und Kalibrierung niemals erfinden;
sie kommen aus `userConfig.json`.

### 6b. Messen statt raten (Optimier-Session)

Vor jedem Test den Nutzer fragen (laut, CPU-Last). Ab 90 °C bricht jedes Werkzeug den Schritt ab und stellt das Profil wieder her.

- **Benchmark** (Dashboard-Knopf „▶ Benchmark“ oder Tray-Menü): Leerlauf → CPU → GPU → CPU+GPU → Abkühlen (~14 min) mit dem
  aktiven Profil. CPU-Last über eigene Threads, GPU-Last über einen WebGL-Shader in einem Edge-Fenster. Grenzen in
  `[Benchmark]` (`GrenzeCpu=95`, `GrenzeGpuHotspot=105`, `GrenzeVrm=105`, `LastSekunden=180`). Ergebnis
  `%ProgramData%\PowerTray\benchmark.json` (Mittel der letzten Minute + Maximum je Phase, alle Temperaturen, Watt, RPM);
  das vorherige landet in `benchmark-vorher.json` und erscheint im Dashboard als grauer Strich (Vorher/Nachher).
- `tools\Measure-Cooling.ps1`: feste Lüfterstufen (CPU 30/60/100 %, Gehäuse 20/70 %) unter CPU-Last (halbe Threadzahl,
  ~Spielelast) → `%ProgramData%\PowerTray\messung.json`, im Dashboard als Balken. Ca. 22 min.
- `tools\Test-Profile.ps1 -Profile Ausgewogen.json`: prüft ein erzeugtes Profil unter derselben Last (4 min).
- Auswertung: Bringt mehr Drehzahl kaum weniger °C, die Kurve dort flacher machen (leiser). Wird es zu heiß, die Punkte
  in `Make-FanProfiles.ps1` für die betroffene Rolle anheben und neu erzeugen. Erkenntnis aus dem Referenz-PC: bei CPU-Last
  ist Gehäuse-Luftstrom mindestens so wichtig wie der CPU-Lüfter.
- `tools\Measure-Noise.ps1 -Mic <Name>`: setzt jede Lüftergruppe nacheinander auf 40/60/80/100 % und misst den Pegel übers
  Mikrofon (`tools\Record-Mic.ps1`, Median über 100-ms-Blöcke, robust gegen kurze Geräusche) → `%ProgramData%\PowerTray\laerm.csv`.
  Ca. 12 min, laut. Vorher in den Windows-Soundeinstellungen beim Mikrofon die **Audioverbesserungen ausschalten**
  (Rauschunterdrückung filtert gleichmäßiges Lüfterrauschen sonst komplett weg); `Record-Mic.ps1` fordert zusätzlich den Raw-Modus an.
- `tools\Log-Session.ps1`: protokolliert während eines Spiels alle 2 s CPU/Board/Lüfter und das aktive Profil → CSV.
  GPU-Werte: AMD Adrenalin schreibt sein Leistungsprotokoll (Strg+Umschalt+L) **erst beim Stoppen** und ignoriert simulierte
  Tasten. Live-Trick: einen freien Lüfteranschluss mit einer Kurve `0,0 → 100,100` auf den GPU-Hotspot legen; dessen
  Steuerwert in `live.json` ist dann die Temperatur.
- Referenz-PC (GTA V Ultra): Bodenlüfter (Filter + Blech nah am Boden) waren bei gleicher Drehzahl ~6 dB lauter als Seite/Oben
  → unten deckeln, Seite/Oben/Hinten arbeiten lassen. CPU-Dauerwärme auf die Abluft hinten legen, nicht auf die Zuluft.
  GPU-Lüfter nie auf 0 %: Zero-RPM erzeugt bei RDNA3 kurze 100-%-Stöße.
- Hinweis: Ist Windows **Smart App Control** aktiv, werden selbst kompilierte Programme blockiert. Die Messwerkzeuge sind
  deshalb reines PowerShell (WinRT für das Mikrofon).

### 6c. Automatik

- `[Automatik]` in `PowerTray.ini`: `ProfilSpiel`, `ProfilIdle`, `ProfilDesktop` auf die passenden `[ProfilN]`-Nummern setzen.
  Frag nach Spielen außerhalb von Steam (Epic, Battle.net, Riot …) und trag deren Exe-Namen in `SpielExe=` ein.
  Steam-Apps, die dauerhaft laufen und kein Spiel sind, in `SteamIgnorieren=` (AppID aus `HKCU\Software\Valve\Steam\RunningAppID`).
### 7. Abschluss prüfen

- Tray-Menü → „Status prüfen …“ muss ohne ⚠ sein („Bericht kopieren“ liefert den Text). Protokoll: `%ProgramData%\PowerTray\powertray.log`.
- Profilwechsel testen: `PowerTray.exe --profile=<Name>` schaltet Energieplan und Lüfterprofil des laufenden PowerTray um.
- Mausrad über dem Tray-Icon: Energieplan (`powercfg /getactivescheme`) und FanControl-Konfiguration wechseln.
- Autostart: `schtasks /Query /TN PowerTray` findet die Aufgabe (Einstellungen → Allgemein);
  in FanControl „Mit Windows starten“ aktiv (Aufgabe `FanControl`).
- **Wichtig für Agenten in paketierten Apps (z. B. Claude Desktop):** Prozesse aus so einer App schreiben `%LOCALAPPDATA%`,
  `%APPDATA%` und `HKCU` in einen privaten Container (`%LOCALAPPDATA%\Packages\<App>\LocalCache`). Eine von dort ausgeführte
  Installation ist für Windows unsichtbar (kein Autostart, Startmenü zeigt ins Leere). Prüfen mit
  `Get-CimInstance Win32_Process -Filter "Name='PowerTray.exe'"`: liegt `ExecutablePath` unter `\Packages\…\LocalCache\`, den
  Nutzer `install.cmd` selbst aus dem Explorer starten lassen.
- Unter Last (Spiel oder Stresstest) kurz prüfen, dass die Lüfter hochdrehen und die Temperaturen im grünen Bereich bleiben.

## Entwicklung

- Bauen: `powershell -File build.ps1` → `bin\` und `dist\PowerTray-Setup.zip`. Kein NuGet, kein SDK.
- Testen: `powershell -File tests\run.ps1` (Sekunden, ohne Framework). Neue Logik dort mit abdecken.
- Aufbau von `src\PowerTray`: steht im Kopf von `PowerTray.cs`. Fehler nie still schlucken, sondern `Log.Error`.
- FanControl ab V290: Das Plugin darf seine Hardware-Sitzung erst öffnen, wenn FanControl fertig gestartet ist (`LiveBridge`, 10 s).
- Code muss mit dem C#-5-Compiler aus .NET Framework 4 kompilieren (keine `$"..."`, kein `?.`, keine `out var`).
- UI-Texte zweisprachig über `L.T("deutsch", "english")`.
