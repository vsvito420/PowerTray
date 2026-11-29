// PowerTray Live-Dashboard - kleiner lokaler Server (nur Node.js, keine Pakete).
// Liest alle 2 s %ProgramData%\PowerTray\live.json (WattSensors-Plugin) und die aktive FanControl-Konfiguration,
// rechnet für jede Lüftergruppe aus, was jede einzelne Kurve gerade "will", und hält 10 min Verlauf.
// Nur lesend: steuert nichts. Erreichbar nur lokal: http://127.0.0.1:8777
'use strict';
const http = require('http');
const fs = require('fs');
const path = require('path');

const PORT = Number(process.env.PT_DASH_PORT || 8777);
const PD = process.env.ProgramData || 'C:\\ProgramData';
const LIVE = path.join(PD, 'PowerTray', 'live.json');
const FC_DIRS = ['C:\\Program Files (x86)\\FanControl', 'C:\\Program Files\\FanControl', path.join(process.env.LOCALAPPDATA || '', 'Programs', 'FanControl')];
const INI_CANDIDATES = [process.env.PT_INI, 'C:\\Tools\\PowerTray\\PowerTray.ini', path.join(process.env.LOCALAPPDATA || '', 'Programs', 'PowerTray', 'PowerTray.ini')].filter(Boolean);
const HIST_LEN = 300; // 10 min bei 2 s

const readText = (p) => { try { return fs.readFileSync(p, 'utf8').replace(/^\uFEFF/, ''); } catch { return null; } };
const readJson = (p) => { const t = readText(p); if (!t) return null; try { return JSON.parse(t); } catch { return null; } };

function readIni(p) {
  const t = readText(p); if (!t) return null;
  const s = {}; let cur = null;
  for (let l of t.split(/\r?\n/)) {
    l = l.trim(); if (!l || l.startsWith(';')) continue;
    const m = l.match(/^\[(.+)\]$/); if (m) { cur = s[m[1]] = {}; continue; }
    const kv = l.match(/^([^=]+)=(.*)$/); if (cur && kv) cur[kv[1].trim()] = kv[2].replace(/\s;.*$/, '').trim();
  }
  return s;
}

const fcDir = FC_DIRS.find((d) => fs.existsSync(path.join(d, 'FanControl.exe'))) || FC_DIRS[0];
const cfgDir = path.join(fcDir, 'Configurations');

// ---- Gehäuse-Layout aus PowerTray.ini ----
const POS = { cpu: 'CPU', gpu: 'GPU', unten: 'Unten', bottom: 'Unten', seite: 'Seite', side: 'Seite', vorne: 'Vorne', front: 'Vorne', hinten: 'Hinten', rear: 'Hinten', back: 'Hinten', oben: 'Oben', top: 'Oben' };
const DEF_IN = { Unten: true, Seite: true, Vorne: true, Hinten: false, Oben: false };
function layout(ini) {
  const g = (ini && ini.Gehaeuse) || {};
  return Object.keys(g).filter((k) => /^(Luefter|Fan)\d+$/i.test(k)).sort((a, b) => parseInt(a.replace(/\D/g, '')) - parseInt(b.replace(/\D/g, '')))
    .map((k) => {
      const p = g[k].split('|').map((x) => x.trim());
      const pos = POS[(p[0] || '').toLowerCase()]; if (!pos) return null;
      const dir = /^(rein|in)$/i.test(p[3] || '') ? true : /^(raus|out)$/i.test(p[3] || '') ? false : DEF_IN[pos];
      return { pos, nick: p[1], count: parseInt(p[2]) || 1, intake: dir, radiator: p.includes('Radiator') || p.includes('AIO') };
    }).filter(Boolean);
}

// ---- Sensorwerte ----
// FanControl-ID -> Wert. LHM-IDs in live.json haben "/0/" nach dem Chip (/lpc/nct6797d/0/temperature/2).
function sensorValue(id, live, pt, sens) {
  if (!id) return null;
  if (id.includes('WattSensors/cpu/package')) return pt.cpuW ?? live['/intelcpu/0/power/0'] ?? null;
  if (id.includes('WattSensors/gpu/board')) return pt.gpuW ?? null;
  if (id.includes('WattSensors/total')) return pt.totW ?? (pt.cpuW != null && pt.gpuW != null ? pt.cpuW + pt.gpuW : null);
  if (id.includes('WattSensors/cpu/percent')) return pt.cpuW != null && pt.cpuMaxW ? pt.cpuW / pt.cpuMaxW * 100 : null;
  if (id.includes('WattSensors/gpu/percent')) return pt.gpuW != null && pt.gpuMaxW ? pt.gpuW / pt.gpuMaxW * 100 : null;
  if (/^ADLX\//.test(id)) return /hotspot/i.test(id) ? pt.gpuHot ?? null : /mem/i.test(id) ? pt.gpuMem ?? null : pt.gpuEdge ?? null;
  if (id in live) return live[id];
  const m = id.match(/^\/(lpc|intelcpu|amdcpu|gpu-\w+|nvme|hdd)\/([^/]+)\/(.+)$/);
  if (m) { const alt = `/${m[1]}/${m[2]}/0/${m[3]}`; if (alt in live) return live[alt]; }
  return null;
}

function interp(pts, x) {
  if (!pts.length || x == null) return null;
  if (x <= pts[0][0]) return pts[0][1];
  for (let i = 1; i < pts.length; i++) if (x <= pts[i][0]) { const a = pts[i - 1], b = pts[i]; return a[1] + (b[1] - a[1]) * (x - a[0]) / Math.max(1e-3, b[0] - a[0]); }
  return pts[pts.length - 1][1];
}

// Art einer Regel -> Farbe/Strich im Dashboard
function kindOf(c, sens) {
  const src = (c.SelectedTempSource && c.SelectedTempSource.Identifier) || '';
  const slow = c.HysteresisConfig && c.HysteresisConfig.ResponseTimeUp >= 10;
  if (/notfall|emergency/i.test(c.Name)) return 'not';
  if (src.includes('WattSensors/cpu')) return 'cpuw';
  if (src.includes('WattSensors/gpu')) return 'gpuw';
  if (src.includes('WattSensors/total')) return 'totw';
  if (sens.Gehaeuseluft && (src === sens.Gehaeuseluft)) return 'luft';
  if (/^ADLX\//.test(src) || (sens.GpuHotspot && src === sens.GpuHotspot)) return 'gpud';
  if (/intelcpu|amdcpu/.test(src)) return slow ? 'cpud' : 'cput';
  return 'other';
}

function leaves(curves, name, ctx, out, depth = 0) {
  const c = curves[name]; if (!c || depth > 6) return;
  if (Array.isArray(c.SelectedFanCurves)) { for (const ch of c.SelectedFanCurves) leaves(curves, ch.Name, ctx, out, depth + 1); return; }
  if (c.Percent != null && !c.Points) { out.push({ name: c.Name, kind: 'flat', input: null, unit: '', want: c.Percent, slow: false }); return; }
  const src = c.SelectedTempSource && c.SelectedTempSource.Identifier;
  const pts = (c.Points || []).map((p) => String(p).split(',').map(Number)).filter((p) => p.length === 2 && p.every(Number.isFinite)).sort((a, b) => a[0] - b[0]);
  const x = sensorValue(src, ctx.live, ctx.pt, ctx.sens);
  const unit = src && src.includes('WattSensors') && !src.includes('percent') ? 'W' : '°C';
  const hy = c.HysteresisConfig || {};
  out.push({ name: c.Name, kind: kindOf(c, ctx.sens), input: x, unit, want: interp(pts, x), slow: (hy.ResponseTimeUp || 0) >= 10, up: hy.ResponseTimeUp, down: hy.ResponseTimeDown, pts });
}

// ---- Zustand + Verlauf ----
let state = { ok: false, error: 'startet …' };
const hist = []; // { t, groups: { id: { pct, wants: [..] } } , cpuT, gpuHot, caseT }
let cfgCache = { file: null, mtime: 0, json: null };

function loadCfg(name) {
  const p = path.join(cfgDir, name || '');
  let st; try { st = fs.statSync(p); } catch { return null; }
  if (cfgCache.file !== p || cfgCache.mtime !== st.mtimeMs) cfgCache = { file: p, mtime: st.mtimeMs, json: readJson(p) };
  return cfgCache.json;
}

function tick() {
  try {
    const lj = readJson(LIVE);
    if (!lj) { state = { ok: false, error: 'live.json fehlt oder ist leer – läuft FanControl mit dem WattSensors-Plugin?' }; return; }
    const live = {}; for (const hw of lj.hw || []) for (const s of hw.s || []) live[s.id] = s.v;
    const pt = lj.pt || {};
    const cache = readJson(path.join(cfgDir, 'CACHE')) || {};
    const profile = cache.CurrentConfigFileName || '';
    const cfg = loadCfg(profile);
    const iniPath = INI_CANDIDATES.find((p) => fs.existsSync(p));
    const ini = iniPath ? readIni(iniPath) : null;
    const sens = (ini && ini.Sensoren) || {};
    const curves = {}; const controls = (cfg && cfg.FanControl && cfg.FanControl.Controls) || [];
    for (const c of (cfg && cfg.FanControl && cfg.FanControl.FanCurves) || []) curves[c.Name] = c;
    const ctx = { live, pt, sens };
    const lhm = (id) => id && id.replace(/^\/(lpc)\/([^/]+)\//, '/$1/$2/0/');

    const groups = layout(ini).map((g, i) => {
      const ctl = controls.find((c) => c.NickName === g.nick);
      const wants = []; if (ctl && ctl.SelectedFanCurve) leaves(curves, ctl.SelectedFanCurve.Name, ctx, wants);
      const isGpu = ctl && /^ADLX\//.test(ctl.Identifier);
      const pct = isGpu ? pt.gpuFanPct ?? null : ctl ? live[lhm(ctl.Identifier)] ?? null : null;
      const rpm = isGpu ? pt.gpuFanRpm ?? null : ctl ? live[lhm(ctl.Identifier).replace('/control/', '/fan/')] ?? null : null;
      const top = wants.reduce((m, w) => (w.want != null && (m == null || w.want > m.want) ? w : m), null);
      return { id: g.pos.toLowerCase() + i, pos: g.pos, nick: g.nick, count: g.count, intake: g.intake, radiator: g.radiator,
        curve: ctl && ctl.SelectedFanCurve ? ctl.SelectedFanCurve.Name : null, stepUp: ctl && ctl.SelectedCommandStepUp, stepDown: ctl && ctl.SelectedCommandStepDown,
        pct, rpm, target: top ? top.want : null, winner: top ? top.name : null, wants };
    });

    const now = Date.now();
    const temps = {
      cpuT: live['/intelcpu/0/temperature/10'] ?? live['/amdcpu/0/temperature/2'] ?? null,
      cpuMax: live['/intelcpu/0/temperature/0'] ?? null,
      cpuW: pt.cpuW ?? live['/intelcpu/0/power/0'] ?? null,
      gpuW: pt.gpuW ?? null, gpuHot: pt.gpuHot ?? null, gpuEdge: pt.gpuEdge ?? null, gpuMem: pt.gpuMem ?? null, gpuLoad: pt.gpuLoad ?? null,
      caseT: sensorValue(sens.Gehaeuseluft || '/lpc/nct6797d/temperature/2', live, pt, sens),
      vrmT: sensorValue(sens.VRM || '/lpc/nct6797d/temperature/1', live, pt, sens),
      chipT: sensorValue(sens.Chipsatz || '/lpc/nct6797d/temperature/5', live, pt, sens),
    };
    hist.push({ t: now, ...temps, g: Object.fromEntries(groups.map((g) => [g.id, { pct: g.pct, rpm: g.rpm, w: g.wants.map((w) => w.want) }])) });
    while (hist.length > HIST_LEN) hist.shift();
    let liveAge = null; try { liveAge = (now - fs.statSync(LIVE).mtimeMs) / 1000; } catch {}
    state = { ok: true, t: now, liveAge, hasGpu: pt.gpuHot != null, profile: profile.replace(/\.json$/i, ''), ini: iniPath, temps, groups };
  } catch (e) { state = { ok: false, error: String(e && e.message || e) }; }
}
tick(); setInterval(tick, 2000);

const STATIC = { '/': 'index.html', '/index.html': 'index.html' };
http.createServer((req, res) => {
  const url = req.url.split('?')[0];
  if (url === '/api/state') { res.writeHead(200, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' }); res.end(JSON.stringify(state)); return; }
  if (url === '/api/history') { res.writeHead(200, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' }); res.end(JSON.stringify(hist)); return; }
  const f = STATIC[url];
  if (f) { res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' }); res.end(fs.readFileSync(path.join(__dirname, f))); return; }
  res.writeHead(404); res.end('nicht gefunden');
}).listen(PORT, '127.0.0.1', () => console.log(`PowerTray-Dashboard: http://127.0.0.1:${PORT}`));
