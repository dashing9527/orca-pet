import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawn, execFile } from 'node:child_process';

const WORKER_DIR = path.dirname(fileURLToPath(import.meta.url));
const PLUGIN_ROOT = path.resolve(WORKER_DIR, '..');
const DEFAULT_PROJECT_ROOT = path.resolve(PLUGIN_ROOT, '..');
const PLUGIN_KEY = 'local.pet-state-bridge';
function getPetRootCachePath() {
  return process.env.APPDATA
    ? path.join(process.env.APPDATA, 'orca', 'plugins', PLUGIN_KEY, 'pet-root-cache.json')
    : '';
}

const REMOTE_ACTIVE_POLL_MS = 60000;
const REMOTE_IDLE_POLL_MS = 120000;
const REMOTE_MAX_BACKOFF_MS = 600000;
const REMOTE_STALE_MS = 180000; // Purge ghost remote tasks after 3 min unreachable
const PROGRESS_COOLDOWN_MS = 6500;
const SUMMARY_POLL_INTERVAL_MS = 30000;
const MAX_RECENT_ACTIONS = 3;
const CRASH_WINDOW_MS = 10 * 60 * 1000;
const MAX_CRASHES_IN_WINDOW = 3;
const CRASH_RESTART_DELAY_MS = 2000;
const UNEXPECTED_EXIT_COOLDOWN_MS = 3000;
const UNEXPECTED_EXIT_MAX_BACKOFF_MS = 300000;
const ZERO_EXIT_WINDOW_MS = 30 * 60 * 1000;
const MAX_ZERO_EXIT_RESTARTS_IN_WINDOW = 5;
const PET_STABLE_RUN_RESET_MS = 60000;
const PET_WATCHDOG_INTERVAL_MS = 30000;
const USER_EXIT_FLAG_FILE = 'user-exit.flag';
const FAILED_ITEM_TTL_MS = 30 * 60 * 1000;
const TOOL_ERROR_DEDUPE_MS = 30 * 1000;
const DISMISSED_FAILURES_FILE = 'dismissed-failures.json';
const MAX_DISMISSED_FAILURES = 50;
const SAFE_SKIN_ID_RE = /^[A-Za-z0-9_-]{1,64}$/;
const SAFE_ENV_NAME_RE = /^[A-Za-z0-9._:-]{1,128}$/;

function stripMarkdown(raw, maxLen = 72) {
  if (!raw || typeof raw !== 'string') return '';
  let s = raw
    .replace(/```[\s\S]*?```/g, ' ')
    .replace(/`([^`]+)`/g, '$1')
    .replace(/\[([^\]]+)\]\([^)]+\)/g, '$1')
    .replace(/!\[([^\]]*)\]\([^)]+\)/g, '$1')
    .replace(/\*\*([^*]+)\*\*/g, '$1')
    .replace(/__([^_]+)__/g, '$1')
    .replace(/(^|\s)[*_]([^*_]+)[*_](?=\s|$)/g, '$1$2')
    .replace(/^\s{0,3}#{1,6}\s+/gm, '')
    .replace(/^\s*>\s?/gm, '')
    .replace(/^\s*[-*+]\s+/gm, '')
    .replace(/^\s*\d+\.\s+/gm, '')
    .replace(/[*`#>]+/g, ' ')
    .replace(/[\r\n]+/g, ' ')
    .replace(/\s{2,}/g, ' ')
    .trim();
  return s.length > maxLen ? `${s.slice(0, maxLen - 1)}…` : s;
}

function summarizeLastLine(raw) {
  if (!raw || typeof raw !== 'string') return '';
  const lines = raw
    .split(/\r?\n/)
    .map((l) => stripMarkdown(l, 120))
    .filter((l) => l.length > 0 && !/^\$?$/.test(l));
  if (lines.length === 0) return '';
  const last = lines[lines.length - 1];
  return last.length > 40 ? `${last.slice(0, 39)}…` : last;
}

function pushRecentAction(item, actionText) {
  const txt = stripMarkdown(actionText, 56);
  if (!txt) return false;
  if (!Array.isArray(item.recentActions)) item.recentActions = [];
  if (item.recentActions[0] === txt) return false;
  item.recentActions = [txt, ...item.recentActions.filter((x) => x !== txt)].slice(0, MAX_RECENT_ACTIONS);
  item.lastAction = txt;
  return true;
}

function summarizeToolInput(tool, input) {
  if (!input || typeof input !== 'object') return '';
  const fileCandidates = [input.file_path, input.Path, input.path, input.TargetFile];
  for (const f of fileCandidates) {
    if (typeof f === 'string' && f.trim()) {
      const base = path.basename(f.trim());
      if (base) return stripMarkdown(base, 36);
    }
  }
  const cmdCandidates = [
    input.command,
    input.CommandLine,
    input.pattern,
    input.query,
    input.url,
    input.toolSummary,
    input.description,
  ];
  for (const c of cmdCandidates) {
    if (typeof c === 'string' && c.trim()) {
      return stripMarkdown(c, 36);
    }
  }
  return '';
}

function resolveHostLabel(hostId) {
  if (!hostId || hostId === 'local') return '';
  if (hostId.startsWith('ssh:')) return hostId.slice(4);
  if (hostId.startsWith('runtime:')) return '远程';
  return hostId;
}

function sanitizeCfgToken(raw) {
  return String(raw ?? '').replace(/[\r\n]+/g, ' ').trim();
}

function isWorkingState(state) {
  return state === 'working';
}

function isAttentionState(state) {
  return state === 'blocked' || state === 'waiting';
}

function getTodayKey() {
  const d = new Date();
  const y = d.getFullYear();
  const m = String(d.getMonth() + 1).padStart(2, '0');
  const day = String(d.getDate()).padStart(2, '0');
  return `${y}-${m}-${day}`;
}

function createFreshDailyStats(today = getTodayKey()) {
  return {
    date: today,
    startedCount: 0,
    completedCount: 0,
    failedCount: 0,
    totalDurationMs: 0,
    startedKeys: [],
    completedKeys: [],
    failedKeys: [],
    sessionDurations: {},
  };
}

function toPublicDailyReport(stats) {
  return {
    date: (stats && stats.date) || getTodayKey(),
    startedCount: Number(stats && stats.startedCount) || 0,
    completedCount: Number(stats && stats.completedCount) || 0,
    failedCount: Number(stats && stats.failedCount) || 0,
    totalDurationMs: Number(stats && stats.totalDurationMs) || 0,
  };
}

function resolveLocalDailySessionKey(ev, wsId = '', fallbackKey = '') {
  // Keep the same priority as the activeItems key so start/finish always land on
  // one daily key, even when an event carries only some of the id fields.
  const raw =
    (ev && (ev.terminalId || ev.paneKey || ev.sessionId || ev.orcaSessionId)) ||
    wsId ||
    fallbackKey ||
    '';
  const trimmed = String(raw).trim();
  return trimmed ? `local:${trimmed}` : '';
}

function resolveRemoteDailySessionKey(envName, worktreeId, fallbackName = '') {
  const env = String(envName || '').trim();
  const wt = String(worktreeId || fallbackName || '').trim();
  if (!env && !wt) return '';
  return `remote:${env}:${wt}`;
}

function recordDailySessionStart(stats, sessionKey) {
  if (!stats || !sessionKey) return false;
  if (!Array.isArray(stats.startedKeys)) stats.startedKeys = [];
  if (stats.startedKeys.includes(sessionKey)) return false;
  stats.startedKeys.push(sessionKey);
  stats.startedCount = (Number(stats.startedCount) || 0) + 1;
  return true;
}

function recordDailySessionDuration(stats, sessionKey, startedAt, endedAt) {
  if (!stats || !sessionKey) return 0;
  if (!stats.sessionDurations || typeof stats.sessionDurations !== 'object' || Array.isArray(stats.sessionDurations)) {
    stats.sessionDurations = {};
  }
  const endMs = Number(endedAt) || Date.now();
  const startMs = Number(startedAt) || endMs;
  const prev = stats.sessionDurations[sessionKey] || { durationMs: 0, lastEndAt: 0 };
  const prevLastEnd = Math.max(0, Number(prev.lastEndAt) || 0);
  const effectiveStart = Math.max(startMs, prevLastEnd);
  const delta = Math.max(0, endMs - effectiveStart);
  stats.sessionDurations[sessionKey] = {
    durationMs: Math.max(0, Number(prev.durationMs) || 0) + delta,
    lastEndAt: Math.max(prevLastEnd, endMs),
  };
  if (delta > 0) {
    stats.totalDurationMs = Math.max(0, Number(stats.totalDurationMs) || 0) + delta;
  }
  return delta;
}

function recordDailySessionCompleted(stats, sessionKey, startedAt, endedAt) {
  if (!stats || !sessionKey) return false;
  let changed = false;
  if (!Array.isArray(stats.completedKeys)) stats.completedKeys = [];
  if (!stats.completedKeys.includes(sessionKey)) {
    stats.completedKeys.push(sessionKey);
    stats.completedCount = (Number(stats.completedCount) || 0) + 1;
    changed = true;
  }
  const delta = recordDailySessionDuration(stats, sessionKey, startedAt, endedAt);
  return changed || delta > 0;
}

function recordDailySessionFailed(stats, sessionKey, startedAt, endedAt) {
  if (!stats || !sessionKey) return false;
  let changed = false;
  if (!Array.isArray(stats.failedKeys)) stats.failedKeys = [];
  if (!stats.failedKeys.includes(sessionKey)) {
    stats.failedKeys.push(sessionKey);
    stats.failedCount = (Number(stats.failedCount) || 0) + 1;
    changed = true;
  }
  const delta = startedAt != null ? recordDailySessionDuration(stats, sessionKey, startedAt, endedAt) : 0;
  return changed || delta > 0;
}

function loadDailyStats(statsPath) {
  const today = getTodayKey();
  const fresh = createFreshDailyStats(today);
  try {
    if (fs.existsSync(statsPath)) {
      const parsed = JSON.parse(fs.readFileSync(statsPath, 'utf8'));
      if (parsed && parsed.date === today) {
        const startedKeys = Array.isArray(parsed.startedKeys)
          ? Array.from(new Set(parsed.startedKeys.map((k) => String(k || '').trim()).filter(Boolean)))
          : [];
        const completedKeys = Array.isArray(parsed.completedKeys)
          ? Array.from(new Set(parsed.completedKeys.map((k) => String(k || '').trim()).filter(Boolean)))
          : [];
        const failedKeys = Array.isArray(parsed.failedKeys)
          ? Array.from(new Set(parsed.failedKeys.map((k) => String(k || '').trim()).filter(Boolean)))
          : [];
        const sessionDurations = {};
        if (parsed.sessionDurations && typeof parsed.sessionDurations === 'object' && !Array.isArray(parsed.sessionDurations)) {
          for (const [k, v] of Object.entries(parsed.sessionDurations)) {
            const key = String(k || '').trim();
            if (!key || !v || typeof v !== 'object') continue;
            sessionDurations[key] = {
              durationMs: Math.max(0, Number(v.durationMs) || 0),
              lastEndAt: Math.max(0, Number(v.lastEndAt) || 0),
            };
          }
        }
        return {
          date: today,
          startedCount: Math.max(startedKeys.length, Number(parsed.startedCount) || 0),
          completedCount: Math.max(completedKeys.length, Number(parsed.completedCount) || 0),
          failedCount: Math.max(failedKeys.length, Number(parsed.failedCount) || 0),
          totalDurationMs: Math.max(0, Number(parsed.totalDurationMs) || 0),
          startedKeys,
          completedKeys,
          failedKeys,
          sessionDurations,
        };
      }
    }
  } catch {
    // ignore
  }
  return fresh;
}

function saveDailyStats(statsPath, stats) {
  if (!statsPath || typeof statsPath !== 'string' || !statsPath.trim()) return;
  try {
    const dir = path.dirname(statsPath);
    if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(statsPath, JSON.stringify(stats, null, 2), 'utf8');
  } catch {
    // ignore
  }
}

function tryLoadDismissedFailures(filePath) {
  if (!filePath || typeof filePath !== 'string' || !filePath.trim()) {
    return { ok: true, items: [] };
  }
  if (!fs.existsSync(filePath)) {
    return { ok: true, items: [] };
  }
  let raw = null;
  for (let attempt = 0; attempt < 3; attempt += 1) {
    try {
      raw = fs.readFileSync(filePath, 'utf8');
      break;
    } catch (err) {
      if (err && err.code === 'ENOENT') {
        return { ok: true, items: [] };
      }
      if (attempt < 2) {
        const until = Date.now() + 25;
        while (Date.now() < until) {
          // brief retry for transient lock
        }
        continue;
      }
      return { ok: false, items: [] };
    }
  }
  if (typeof raw !== 'string' || !raw.trim()) {
    return { ok: false, items: [] };
  }
  try {
    const parsed = JSON.parse(raw);
    if (!parsed || typeof parsed !== 'object' || !Array.isArray(parsed.items)) {
      return { ok: false, items: [] };
    }
    const seen = new Set();
    const result = [];
    for (const item of parsed.items) {
      if (!item || typeof item !== 'object') continue;
      const id = typeof item.id === 'string' ? item.id.trim() : '';
      if (!id) continue;
      const key = id.toLowerCase();
      if (seen.has(key)) continue;
      seen.add(key);
      result.push({
        id,
        workspaceName: typeof item.workspaceName === 'string' ? item.workspaceName : '',
        worktreeId: typeof item.worktreeId === 'string' ? item.worktreeId : '',
        errorSummary: typeof item.errorSummary === 'string' ? item.errorSummary : '',
        at: Number(item.at) || 0,
        dismissedAt: Number(item.dismissedAt) || 0,
      });
      if (result.length >= MAX_DISMISSED_FAILURES) break;
    }
    return { ok: true, items: result };
  } catch {
    return { ok: false, items: [] };
  }
}

function loadDismissedFailures(filePath) {
  return tryLoadDismissedFailures(filePath).items;
}

function saveDismissedFailures(filePath, items) {
  if (!filePath || typeof filePath !== 'string' || !filePath.trim()) return false;
  try {
    const dir = path.dirname(filePath);
    if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
    const seen = new Set();
    const normalized = [];
    const now = Date.now();
    for (const item of Array.isArray(items) ? items : []) {
      if (!item || typeof item !== 'object') continue;
      const id = typeof item.id === 'string' ? item.id.trim() : '';
      if (!id) continue;
      const key = id.toLowerCase();
      if (seen.has(key)) continue;
      seen.add(key);
      normalized.push({
        id,
        workspaceName: typeof item.workspaceName === 'string' ? item.workspaceName : '',
        worktreeId: typeof item.worktreeId === 'string' ? item.worktreeId : '',
        errorSummary: typeof item.errorSummary === 'string' ? item.errorSummary : '',
        at: Number(item.at) || 0,
        dismissedAt: Number(item.dismissedAt) || now,
      });
    }
    normalized.sort((a, b) => (b.dismissedAt || 0) - (a.dismissedAt || 0));
    const capped = normalized.slice(0, MAX_DISMISSED_FAILURES);
    const payload = {
      version: 1,
      updatedAt: now,
      items: capped,
    };
    const content = JSON.stringify(payload, null, 2);
    const tmpPath = `${filePath}.tmp.${process.pid}`;
    for (let attempt = 0; attempt < 3; attempt += 1) {
      try {
        fs.writeFileSync(tmpPath, content, 'utf8');
        fs.renameSync(tmpPath, filePath);
        return true;
      } catch (err) {
        if (attempt < 2 && err && (err.code === 'EBUSY' || err.code === 'EPERM' || err.code === 'EACCES')) {
          const until = Date.now() + 25;
          while (Date.now() < until) {
            // brief retry for transient lock
          }
          continue;
        }
        try {
          if (fs.existsSync(tmpPath)) fs.unlinkSync(tmpPath);
        } catch {
          // ignore
        }
        return false;
      }
    }
  } catch {
    return false;
  }
  return false;
}

function parseCfg(cfgPath) {
  const defaults = {
    Skin: 'orca',
    CountStyle: 'A',
    PanelTheme: 'orca',
    PrivacyMode: '0',
    AutoDndFullscreen: '1',
    ManualDnd: '0',
    StuckMinutes: '10',
    AutoStart: '1',
    AutoSwitch: '1',
    MiniMode: '0',
    MinDwellSeconds: '9',
    FallbackPollSeconds: '60',
    ShowStartToast: 'True',
    ShowProgressToast: 'True',
    ShowFinishToast: 'True',
    ToastCooldownSeconds: '7',
  };
  const map = { ...defaults };
  try {
    if (fs.existsSync(cfgPath)) {
      const lines = fs.readFileSync(cfgPath, 'utf8').split(/\r?\n/);
      for (const raw of lines) {
        const line = raw.trim();
        const eq = line.indexOf('=');
        if (eq <= 0) continue;
        const k = line.slice(0, eq).trim();
        const v = line.slice(eq + 1).trim();
        if (k) map[k] = v;
      }
    }
  } catch {
    // ignore
  }
  return map;
}

function writeCfg(cfgPath, updates) {
  if (!cfgPath || typeof cfgPath !== 'string' || !cfgPath.trim()) {
    return null;
  }
  const current = parseCfg(cfgPath);
  const merged = { ...current, ...updates };
  const dir = path.dirname(cfgPath);
  if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
  const lines = [];
  for (const [rawK, rawV] of Object.entries(merged)) {
    if (rawV === undefined || rawV === null) continue;
    const k = sanitizeCfgToken(rawK).replace(/=/g, '');
    const v = sanitizeCfgToken(rawV);
    if (!k) continue;
    if (k === 'StateFilePath' && !v) continue;
    lines.push(`${k}=${v}`);
  }
  const content = `${lines.join('\r\n')}\r\n`;
  let lastErr = null;
  for (let attempt = 0; attempt < 3; attempt += 1) {
    try {
      // In-place write reliably triggers FileSystemWatcher Changed on Windows (including older OrcaPet.exe)
      fs.writeFileSync(cfgPath, content, 'utf8');
      return merged;
    } catch (err) {
      lastErr = err;
      if (attempt < 2 && err && (err.code === 'EBUSY' || err.code === 'EPERM' || err.code === 'EACCES')) {
        const until = Date.now() + 25;
        while (Date.now() < until) {
          // brief retry for transient file lock
        }
        continue;
      }
      throw err;
    }
  }
  throw lastErr;
}

function parseBool(v, fallback = false) {
  if (typeof v === 'boolean') return v;
  const s = String(v ?? '').trim().toLowerCase();
  if (s === '1' || s === 'true') return true;
  if (s === '0' || s === 'false') return false;
  return fallback;
}

function resolveOrcaBin() {
  const localAppData = process.env.LOCALAPPDATA || '';
  const candidate = path.join(localAppData, 'Programs', 'orca', 'resources', 'bin', 'orca.exe');
  return fs.existsSync(candidate) ? candidate : 'orca.exe';
}

function queryPetProcessInfo(expectedExePath) {
  return new Promise((resolve) => {
    const exeNorm = expectedExePath ? path.resolve(expectedExePath).replace(/'/g, "''") : '';
    const script = exeNorm
      ? `$target = '${exeNorm}'.ToLowerInvariant(); $w = Get-CimInstance Win32_Process -Filter "Name='OrcaPet.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant() -eq $target } | Select-Object -First 1; if ($w) { $p = Get-Process -Id $w.ProcessId -ErrorAction SilentlyContinue; if ($p) { $ws = [Math]::Round($p.WorkingSet64 / 1MB, 1); Write-Output ($p.Id.ToString() + '|' + $ws.ToString('F1', [System.Globalization.CultureInfo]::InvariantCulture)) } else { Write-Output 'NONE' } } else { Write-Output 'NONE' }`
      : "$p = Get-Process -Name 'OrcaPet' -ErrorAction SilentlyContinue | Select-Object -First 1; if ($p) { $ws = [Math]::Round($p.WorkingSet64 / 1MB, 1); Write-Output ($p.Id.ToString() + '|' + $ws.ToString('F1', [System.Globalization.CultureInfo]::InvariantCulture)) } else { Write-Output 'NONE' }";
    execFile(
      'powershell.exe',
      ['-NoProfile', '-Command', script],
      { windowsHide: true, timeout: 4000 },
      (err, stdout) => {
        if (err || !stdout) return resolve({ running: false, pid: null, memoryMb: 0 });
        const txt = stdout.trim();
        if (!txt || txt === 'NONE') return resolve({ running: false, pid: null, memoryMb: 0 });
        const parts = txt.split('|');
        const pid = Number(parts[0]) || null;
        const memoryMb = Number(parts[1]) || 0;
        resolve({ running: Boolean(pid), pid, memoryMb });
      },
    );
  });
}

function killPetProcess(targetPid, expectedExePath) {
  return new Promise((resolve) => {
    if (!expectedExePath) return resolve();
    const safePath = path.resolve(String(expectedExePath)).replace(/'/g, "''");
    const pidNum = Number(targetPid);
    const script = Number.isInteger(pidNum) && pidNum > 0
      ? `$target = '${safePath}'.ToLowerInvariant(); $w = Get-CimInstance Win32_Process -Filter "ProcessId=${pidNum}" -ErrorAction SilentlyContinue | Select-Object -First 1; if ($w -and $w.ExecutablePath -and $w.ExecutablePath.ToLowerInvariant() -eq $target) { Stop-Process -Id ${pidNum} -Force -ErrorAction SilentlyContinue }`
      : `$target = '${safePath}'.ToLowerInvariant(); Get-CimInstance Win32_Process -Filter "Name='OrcaPet.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant() -eq $target } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }`;
    execFile(
      'powershell.exe',
      ['-NoProfile', '-Command', script],
      { windowsHide: true, timeout: 5000 },
      () => resolve(),
    );
  });
}

function resolveContainedPng(folder, relName) {
  if (!folder || typeof relName !== 'string' || !relName.trim()) return null;
  const folderAbs = path.resolve(folder);
  const fullAbs = path.resolve(folderAbs, relName.trim());
  if (!fullAbs.toLowerCase().startsWith(folderAbs.toLowerCase() + path.sep)) return null;
  if (!fullAbs.toLowerCase().endsWith('.png')) return null;
  return fullAbs;
}

const BOT_LIST_CACHE_MS = 5 * 60 * 1000;
const ATTENTION_ACTIVE_POLL_MS = 20000;
const ATTENTION_IDLE_POLL_MS = 25000;

function queryBotListCli(execFileFn = execFile, orcaBin = resolveOrcaBin()) {
  return new Promise((resolve) => {
    execFileFn(
      orcaBin,
      ['bot', 'list', '--json'],
      { windowsHide: true, timeout: 5000, maxBuffer: 2 * 1024 * 1024 },
      (err, stdout) => {
        if (err || !stdout) return resolve(null);
        try {
          const parsed = JSON.parse(stdout);
          if (parsed && parsed.ok && parsed.result && Array.isArray(parsed.result.bots)) {
            const bots = parsed.result.bots.filter((b) => b && typeof b.name === 'string' && b.name.trim() && !b.paused);
            const localBots = bots.filter((b) => !b.server);
            const chosen = localBots.length > 0 ? localBots : bots;
            return resolve(chosen.map((b) => b.name.trim()));
          }
        } catch {
          // ignore
        }
        return resolve(null);
      },
    );
  });
}

function querySingleBotNeedsYouCli(botName, execFileFn = execFile, orcaBin = resolveOrcaBin()) {
  return new Promise((resolve) => {
    const args = botName
      ? ['bot', 'item', 'list', '--bot', botName, '--status', 'needs_you', '--limit', '20', '--json']
      : ['bot', 'item', 'list', '--status', 'needs_you', '--limit', '20', '--json'];
    execFileFn(
      orcaBin,
      args,
      { windowsHide: true, timeout: 5000, maxBuffer: 4 * 1024 * 1024 },
      (err, stdout) => {
        if (err || !stdout) return resolve(null);
        try {
          const parsed = JSON.parse(stdout);
          if (parsed && parsed.ok && parsed.result && Array.isArray(parsed.result.items)) {
            return resolve(parsed.result.items);
          }
        } catch {
          // ignore
        }
        return resolve(null);
      },
    );
  });
}

async function queryBotItemsCli(botNames, execFileFn = execFile, orcaBin = resolveOrcaBin()) {
  // An empty bot list is a successful "no bots" observation: do not fall back to the
  // global command, which is guaranteed to fail outside a bot's chat.
  if (Array.isArray(botNames) && botNames.length === 0) return [];
  const targets = Array.isArray(botNames) && botNames.length > 0 ? botNames : [null];
  const merged = [];
  const seen = new Set();
  let anySucceeded = false;

  for (const botName of targets) {
    const items = await querySingleBotNeedsYouCli(botName, execFileFn, orcaBin);
    if (!Array.isArray(items)) continue;
    anySucceeded = true;
    for (const it of items) {
      if (!it) continue;
      const dedupeKey = String(it.uid || `${botName || ''}:${it.number || ''}`);
      if (dedupeKey && seen.has(dedupeKey)) continue;
      if (dedupeKey) seen.add(dedupeKey);
      merged.push(it);
    }
  }

  return anySucceeded ? merged : null;
}

function shouldRefreshBotList(now, lastSyncAt, cacheMs = BOT_LIST_CACHE_MS) {
  return lastSyncAt === 0 || now - lastSyncAt >= cacheMs;
}

function updateBotListCache(prevNames, prevSyncAt, bots, now) {
  // null/undefined means the CLI failed: keep the last known cache and retry later.
  if (!Array.isArray(bots)) return { names: prevNames, syncAt: prevSyncAt };
  // An empty array is a valid success (all bots paused, deleted, or none): clear the cache
  // and stamp the sync so we do not re-query vanished bots every polling cycle.
  return { names: bots, syncAt: now };
}

function buildNeedsYouEntries(items) {
  const needsYou = [];
  if (!Array.isArray(items)) return needsYou;
  for (const it of items) {
    if (!it) continue;
    const st = String(it.status || '').toLowerCase();
    if (st !== 'needs_you' && st !== 'needs-you') continue;
    needsYou.push({
      // uid is globally unique; number is only the bot-local ordinal and collides across bots.
      id: `item:${it.uid || it.number}:v${it.version || 1}`,
      number: it.number || 0,
      title: stripMarkdown(it.title || '待处理事项', 48),
      status: st,
    });
  }
  return needsYou;
}

function queryWorktreePsCli(extraArgs = []) {
  return new Promise((resolve) => {
    execFile(
      resolveOrcaBin(),
      ['worktree', 'ps', '--json', ...extraArgs],
      { windowsHide: true, timeout: 6000, maxBuffer: 4 * 1024 * 1024 },
      (err, stdout) => {
        if (err || !stdout) return resolve(null);
        try {
          const parsed = JSON.parse(stdout);
          if (parsed && parsed.ok && parsed.result && Array.isArray(parsed.result.worktrees)) {
            return resolve(parsed.result.worktrees);
          }
        } catch {
          // ignore
        }
        return resolve(null);
      },
    );
  });
}

function normalizePetRoot(raw) {
  if (!raw || typeof raw !== 'string') return '';
  let p = raw.trim().replace(/^["']|["']$/g, '');
  if (!p) return '';
  p = path.resolve(p);
  if (p.toLowerCase().endsWith(`${path.sep}orcapet.exe`)) {
    p = path.dirname(p);
  }
  if (path.basename(p).toLowerCase() === 'bin') {
    p = path.dirname(p);
  }
  return p;
}

function isValidPetRoot(rootDir) {
  return Boolean(rootDir && fs.existsSync(path.join(rootDir, 'bin', 'OrcaPet.exe')));
}

function isAvaloniaPetRoot(rootDir) {
  if (!rootDir) return false;
  const binDir = path.join(rootDir, 'bin');
  return fs.existsSync(path.join(binDir, 'OrcaPet.Core.dll'))
    || fs.existsSync(path.join(binDir, 'Avalonia.Base.dll'));
}

function loadCachedPetRoot() {
  const cachePath = getPetRootCachePath();
  if (!cachePath) return '';
  try {
    if (!fs.existsSync(cachePath)) return '';
    const parsed = JSON.parse(fs.readFileSync(cachePath, 'utf8'));
    return parsed && typeof parsed.petRoot === 'string' ? normalizePetRoot(parsed.petRoot) : '';
  } catch {
    return '';
  }
}

function saveCachedPetRoot(rootDir) {
  const cachePath = getPetRootCachePath();
  if (!cachePath || !rootDir) return;
  try {
    const normalized = normalizePetRoot(rootDir);
    if (!normalized) return;
    const prev = loadCachedPetRoot();
    if (prev && prev.toLowerCase() === normalized.toLowerCase()) return;
    const dir = path.dirname(cachePath);
    if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
    const tmp = `${cachePath}.tmp.${process.pid}`;
    fs.writeFileSync(tmp, JSON.stringify({ petRoot: normalized, updatedAt: Date.now() }, null, 2), 'utf8');
    fs.renameSync(tmp, cachePath);
  } catch {
    // non-fatal
  }
}

function discoverInstallProvenancePetRoot(pluginRoot = PLUGIN_ROOT) {
  const candidates = [];
  const hashName = path.basename(pluginRoot);
  const provDir = path.resolve(pluginRoot, '..', '.install-provenance');
  const provenanceFiles = [
    path.join(provDir, `${hashName}.json`),
    path.join(provDir, hashName),
  ];
  try {
    if (fs.existsSync(provDir)) {
      const jsonFiles = fs.readdirSync(provDir)
        .filter((f) => f.toLowerCase().endsWith('.json'))
        .map((f) => {
          const full = path.join(provDir, f);
          let mtimeMs = 0;
          try { mtimeMs = fs.statSync(full).mtimeMs; } catch { /* ignore */ }
          return { full, mtimeMs };
        })
        .sort((a, b) => b.mtimeMs - a.mtimeMs)
        .map((x) => x.full);
      for (const jf of jsonFiles) {
        if (!provenanceFiles.includes(jf)) provenanceFiles.push(jf);
      }
    }
  } catch {
    // ignore
  }
  provenanceFiles.push(path.resolve(pluginRoot, '..', '..', 'plugins.lock.json'));

  for (const file of provenanceFiles) {
    try {
      if (!fs.existsSync(file)) continue;
      const parsed = JSON.parse(fs.readFileSync(file, 'utf8'));
      const entry = parsed && parsed.entry
        ? parsed.entry
        : (parsed && parsed.plugins && parsed.plugins[PLUGIN_KEY]);
      const src = entry && entry.source;
      if (src && src.kind === 'local-path' && typeof src.path === 'string' && src.path.trim()) {
        const pluginSrcPath = path.resolve(src.path.trim());
        candidates.push(normalizePetRoot(path.resolve(pluginSrcPath, '..')));
        candidates.push(normalizePetRoot(pluginSrcPath));
      }
    } catch {
      // ignore malformed provenance
    }
  }
  const seen = new Set();
  const valid = [];
  for (const c of candidates) {
    if (!c) continue;
    const key = c.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    if (isValidPetRoot(c)) valid.push(c);
  }
  return valid.find((c) => isAvaloniaPetRoot(c)) || valid[0] || '';
}

const RUNTIME_RELEASE_REPO = 'dashing9527/orca-pet';
const RUNTIME_DOWNLOAD_TIMEOUT_MS = 120000;

function readPluginVersion(pluginRoot = PLUGIN_ROOT) {
  try {
    const manifestPath = path.join(pluginRoot, 'orca-plugin.json');
    if (fs.existsSync(manifestPath)) {
      const parsed = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
      if (parsed && typeof parsed.version === 'string' && /^[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?$/.test(parsed.version.trim())) {
        return parsed.version.trim();
      }
    }
  } catch {
    // fallback
  }
  return '1.0.11';
}

function getDefaultRuntimeDir(version, localAppData = process.env.LOCALAPPDATA) {
  const safeVer = String(version || '1.0.11').replace(/[^A-Za-z0-9._-]/g, '');
  const base = (typeof localAppData === 'string' && localAppData.trim())
    ? localAppData.trim()
    : (process.env.APPDATA || path.join(os.homedir(), '.orca-pet'));
  return path.join(base, 'OrcaPet', `runtime-${safeVer}`);
}

function getRuntimeDownloadUrl(version, overrideUrl = '') {
  const custom = typeof overrideUrl === 'string' ? overrideUrl.trim() : '';
  if (custom) {
    let parsed;
    try {
      parsed = new URL(custom);
    } catch {
      throw new Error(`无效的运行时下载地址：${custom}`);
    }
    if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') {
      throw new Error(`运行时下载地址仅支持 http/https：${custom}`);
    }
    return parsed.toString();
  }
  const safeVer = String(version || '1.0.11').replace(/[^A-Za-z0-9._-]/g, '');
  return `https://github.com/${RUNTIME_RELEASE_REPO}/releases/download/v${safeVer}/orca-pet-runtime-${safeVer}.zip`;
}

function downloadWithCurlSilent(url, outPath) {
  return new Promise((resolve, reject) => {
    execFile(
      'curl.exe',
      ['-fL', '--retry', '2', '--connect-timeout', '15', '--max-time', '120', '-o', outPath, url],
      { windowsHide: true, timeout: RUNTIME_DOWNLOAD_TIMEOUT_MS + 10000 },
      (err, _stdout, stderr) => {
        if (err) {
          const detail = (stderr && stderr.trim()) || err.message || String(err);
          return reject(new Error(`curl 下载失败：${detail}`));
        }
        resolve();
      },
    );
  });
}

function extractZipSilent(zipPath, destDir) {
  return new Promise((resolve, reject) => {
    const safeZip = path.resolve(zipPath).replace(/'/g, "''");
    const safeDest = path.resolve(destDir).replace(/'/g, "''");
    const script = `Expand-Archive -LiteralPath '${safeZip}' -DestinationPath '${safeDest}' -Force`;
    execFile(
      'powershell.exe',
      ['-NoProfile', '-NonInteractive', '-Command', script],
      { windowsHide: true, timeout: RUNTIME_DOWNLOAD_TIMEOUT_MS },
      (err, _stdout, stderr) => {
        if (err) {
          const detail = (stderr && stderr.trim()) || err.message || String(err);
          return reject(new Error(`解压失败：${detail}`));
        }
        resolve();
      },
    );
  });
}

function pickStaticFallbackPetRoot(opts = {}) {
  const provenanceRoot = opts.provenanceRoot !== undefined ? opts.provenanceRoot : discoverInstallProvenancePetRoot();
  const siblingRoot = opts.siblingRoot !== undefined ? opts.siblingRoot : normalizePetRoot(DEFAULT_PROJECT_ROOT);
  const managedRoot = opts.managedRoot !== undefined
    ? opts.managedRoot
    : normalizePetRoot(getDefaultRuntimeDir(readPluginVersion()));
  const cachedRoot = opts.cachedRoot !== undefined ? opts.cachedRoot : loadCachedPetRoot();
  // Priority: install-provenance > sibling-repo > managed-runtime > cached-root
  const rawList = [
    { root: normalizePetRoot(provenanceRoot), source: 'install-provenance' },
    { root: normalizePetRoot(siblingRoot), source: 'sibling-repo' },
    { root: normalizePetRoot(managedRoot), source: 'managed-runtime' },
    { root: normalizePetRoot(cachedRoot), source: 'cached-root' },
  ];
  const valid = [];
  const seen = new Set();
  for (const item of rawList) {
    if (!item.root) continue;
    const key = item.root.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    if (isValidPetRoot(item.root)) {
      valid.push({ ...item, isAvalonia: isAvaloniaPetRoot(item.root) });
    }
  }
  return valid.find((x) => x.isAvalonia) || valid[0] || null;
}

function discoverRunningPetCandidates() {
  return new Promise((resolve) => {
    const script = "Get-CimInstance Win32_Process -Filter \"Name='OrcaPet.exe'\" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath } | ForEach-Object { $ws = 0; $p = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue; if ($p) { $ws = [Math]::Round($p.WorkingSet64 / 1MB, 1) }; Write-Output ($_.ProcessId.ToString() + '|' + $ws.ToString('F1', [System.Globalization.CultureInfo]::InvariantCulture) + '|' + $_.ExecutablePath) }";
    execFile('powershell.exe', ['-NoProfile', '-Command', script], { windowsHide: true, timeout: 4000 }, (err, stdout) => {
      if (err || !stdout) return resolve([]);
      const seen = new Set();
      const list = [];
      for (const rawLine of stdout.split(/\r?\n/)) {
        const line = rawLine.trim();
        if (!line) continue;
        const firstIdx = line.indexOf('|');
        if (firstIdx <= 0) continue;
        const secondIdx = line.indexOf('|', firstIdx + 1);
        const pid = Number(line.slice(0, firstIdx)) || null;
        let memoryMb = 0;
        let exePath = '';
        if (secondIdx > firstIdx) {
          memoryMb = Number(line.slice(firstIdx + 1, secondIdx)) || 0;
          exePath = line.slice(secondIdx + 1).trim();
        } else {
          exePath = line.slice(firstIdx + 1).trim();
        }
        if (!exePath) continue;
        const root = normalizePetRoot(exePath);
        if (!root || !isValidPetRoot(root)) continue;
        const key = root.toLowerCase();
        if (seen.has(key)) continue;
        seen.add(key);
        list.push({
          root,
          exePath: path.resolve(exePath),
          pid,
          memoryMb,
          isAvalonia: isAvaloniaPetRoot(root),
        });
      }
      resolve(list);
    });
  });
}

function getLocalOverridesPath(skinsDir) {
  return path.join(skinsDir, 'local.overrides.json');
}

function loadLocalSkinOverrides(skinsDir) {
  const map = {};
  try {
    const p = getLocalOverridesPath(skinsDir);
    if (!fs.existsSync(p)) return map;
    const parsed = JSON.parse(fs.readFileSync(p, 'utf8'));
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      for (const [k, v] of Object.entries(parsed)) {
        if (!SAFE_SKIN_ID_RE.test(k)) continue;
        if (Array.isArray(v)) {
          map[k] = v.map((x) => String(x ?? '').trim()).filter(Boolean);
        } else if (typeof v === 'string') {
          map[k] = v.split(/[,，]/).map((x) => x.trim()).filter(Boolean);
        }
      }
    }
  } catch {
    // ignore malformed local overrides
  }
  return map;
}

function saveLocalSkinOverrides(skinsDir, map) {
  if (!fs.existsSync(skinsDir)) fs.mkdirSync(skinsDir, { recursive: true });
  const target = getLocalOverridesPath(skinsDir);
  const tmp = `${target}.tmp.${process.pid}`;
  fs.writeFileSync(tmp, `${JSON.stringify(map, null, 2)}\n`, 'utf8');
  fs.renameSync(tmp, target);
}

function scanSkins(skinsDir) {
  const list = [];
  const overrides = loadLocalSkinOverrides(skinsDir);
  try {
    if (!fs.existsSync(skinsDir)) return list;
    const entries = fs.readdirSync(skinsDir, { withFileTypes: true }).filter((d) => d.isDirectory());
    entries.sort((a, b) => a.name.localeCompare(b.name));
    for (const d of entries) {
      const folder = path.join(skinsDir, d.name);
      const jsonPath = path.join(folder, 'skin.json');
      let meta = {};
      if (fs.existsSync(jsonPath)) {
        try {
          meta = JSON.parse(fs.readFileSync(jsonPath, 'utf8'));
        } catch {
          meta = {};
        }
      }
      let thumbDataUrl = null;
      const idleCandidate =
        (meta.frames && Array.isArray(meta.frames.idle) && meta.frames.idle[0]) ||
        (fs.existsSync(path.join(folder, 'idle_1.png')) ? 'idle_1.png' : null) ||
        (fs.existsSync(path.join(folder, 'idle.png')) ? 'idle.png' : null);
      if (idleCandidate) {
        const pngPath = resolveContainedPng(folder, idleCandidate);
        try {
          if (pngPath && fs.existsSync(pngPath)) {
            const buf = fs.readFileSync(pngPath);
            if (buf.length <= 200 * 1024) {
              thumbDataUrl = `data:image/png;base64,${buf.toString('base64')}`;
            }
          }
        } catch {
          // ignore
        }
      }

      // Priority: local.overrides.json > skin.json default
      const hasOverride = Object.prototype.hasOwnProperty.call(overrides, d.name);
      const forRaw = hasOverride ? overrides[d.name] : meta.for;
      const forText = Array.isArray(forRaw) ? forRaw.join(', ') : typeof forRaw === 'string' ? forRaw : '';
      list.push({
        id: d.name,
        displayName: meta.displayName || meta.name || d.name,
        builtin: meta.builtin || (d.name === 'mikan' ? 'cat' : d.name === 'wisp' ? 'wisp' : 'orca'),
        forText,
        hasLocalOverride: hasOverride,
        thumbDataUrl,
      });
    }
  } catch {
    // ignore
  }
  return list;
}

function findLatestCrashLog(logsDir) {
  try {
    if (!fs.existsSync(logsDir)) return null;
    const files = fs
      .readdirSync(logsDir)
      .filter((f) => f.startsWith('crash-') && f.endsWith('.log'))
      .sort()
      .reverse();
    return files.length > 0 ? path.join(logsDir, files[0]) : null;
  } catch {
    return null;
  }
}

export default async function activate(orca, testHooks = null) {
  const pluginRoot = (testHooks && typeof testHooks.pluginRoot === 'string' && testHooks.pluginRoot.trim())
    ? path.resolve(testHooks.pluginRoot)
    : PLUGIN_ROOT;
  const pluginVersion = (testHooks && typeof testHooks.pluginVersion === 'string' && testHooks.pluginVersion.trim())
    ? testHooks.pluginVersion.trim()
    : readPluginVersion(pluginRoot);
  const managedRuntimeDir = (testHooks && typeof testHooks.defaultRuntimeDir === 'string' && testHooks.defaultRuntimeDir.trim())
    ? path.resolve(testHooks.defaultRuntimeDir)
    : getDefaultRuntimeDir(pluginVersion);
  const fetchFn = (testHooks && typeof testHooks.fetch === 'function') ? testHooks.fetch : globalThis.fetch;
  const curlDownloadFn = (testHooks && typeof testHooks.curlDownload === 'function') ? testHooks.curlDownload : downloadWithCurlSilent;
  const extractZipFn = (testHooks && typeof testHooks.extractZip === 'function') ? testHooks.extractZip : extractZipSilent;
  const spawnFn = (testHooks && typeof testHooks.spawn === 'function') ? testHooks.spawn : spawn;
  const queryProcFn = (testHooks && typeof testHooks.queryPetProcessInfo === 'function') ? testHooks.queryPetProcessInfo : queryPetProcessInfo;
  const killProcFn = (testHooks && typeof testHooks.killPetProcess === 'function') ? testHooks.killPetProcess : killPetProcess;
  const discoverCandidatesFn = (testHooks && typeof testHooks.discoverRunningPetCandidates === 'function') ? testHooks.discoverRunningPetCandidates : discoverRunningPetCandidates;
  const crashRestartDelayMs = (testHooks && Number.isFinite(testHooks.crashRestartDelayMs)) ? testHooks.crashRestartDelayMs : CRASH_RESTART_DELAY_MS;
  const unexpectedExitCooldownMs = (testHooks && Number.isFinite(testHooks.unexpectedExitCooldownMs)) ? testHooks.unexpectedExitCooldownMs : UNEXPECTED_EXIT_COOLDOWN_MS;
  const unexpectedExitMaxBackoffMs = (testHooks && Number.isFinite(testHooks.unexpectedExitMaxBackoffMs)) ? testHooks.unexpectedExitMaxBackoffMs : UNEXPECTED_EXIT_MAX_BACKOFF_MS;
  const stableRunResetMs = (testHooks && Number.isFinite(testHooks.stableRunResetMs)) ? testHooks.stableRunResetMs : PET_STABLE_RUN_RESET_MS;
  const watchdogIntervalMs = (testHooks && Number.isFinite(testHooks.watchdogIntervalMs)) ? testHooks.watchdogIntervalMs : PET_WATCHDOG_INTERVAL_MS;
  const ignoreDisableAutostartEnv = Boolean(testHooks && testHooks.ignoreDisableAutostartEnv);

  let configuredPetRoot = '';
  let configuredRuntimeDownloadUrl = '';
  let resolvedPetRoot = '';
  let petRootSource = 'unresolved';
  /** @type {Array<{ root: string; exePath: string; pid: number | null; isAvalonia: boolean }>} */
  let discoveredCandidates = [];
  let runtimeInstallInFlight = null;
  let runtimeInstallState = {
    status: 'idle',
    message: '',
    error: '',
    targetDir: managedRuntimeDir,
    url: '',
    updatedAt: 0,
  };
  let configuredStateFilePath = '';
  let stateFilePath = '';
  /** @type {string[]} */
  let remoteEnvironments = [];
  let totalWorktrees = 0;
  let eventSeq = 0;
  let lastEvent = null;
  let flushTimer = null;
  let restartTimer = null;
  let petWatchdogTimer = null;
  let attentionTimer = null;
  let activeProgressTimer = null;
  let remotePollTimer = null;
  let remoteFailStreak = 0;
  let disposed = false;

  /** @type {Map<string, number>} */
  const remoteLastSuccessAt = new Map();
  /** @type {Set<string>} */
  const remoteOfflineSet = new Set();

  let attentionState = {
    needsYou: [],
    unreadCount: 0,
    permissionItems: [],
  };
  let lastItemsSyncAt = 0;
  let cachedBotNames = [];
  let lastBotListSyncAt = 0;

  let petChild = null;
  let launchInFlight = null;
  let userRequestedStop = false;
  let crashCircuitOpen = false;
  let zeroExitCircuitOpen = false;
  let isPersistingSettings = false;
  let unexpectedExitStreak = 0;
  let lastPetLaunchAt = 0;
  let lastUnexpectedLogAt = 0;
  /** @type {number[]} */
  let crashTimestamps = [];
  /** @type {number[]} */
  let zeroExitTimestamps = [];

  // Lightweight caches for instant panel getState (<5ms) without blocking on PowerShell/CLI
  let cachedProcInfo = { running: false, pid: null, memoryMb: 0, checkedAt: 0 };
  let cachedSkins = { dir: '', sig: '', list: [] };
  let cachedLatestCrash = { dir: '', checkedAt: 0, file: null };
  let bgRefreshPromise = null;
  let lastBgRefreshAt = 0;
  const BG_REFRESH_THROTTLE_MS = 3000;

  /** @type {Map<string, { id: string; name: string; path: string; kind: string; hostId: string; hostLabel: string; unread: boolean }>} */
  const workspacesById = new Map();
  /** @type {Map<string, any>} */
  const activeItems = new Map();
  /** @type {Map<string, any>} */
  const remoteActiveItems = new Map();
  /** @type {Array<{ id: string; workspaceName: string; agentType: string; worktreeId: string; errorSummary: string; hostLabel: string; at: number }>} */
  let failedItems = [];
  /** @type {Map<string, { agentType: string; title: string }>} */
  const agentMetaCache = new Map();
  /** @type {Map<string, { tool: string; at: number }>} */
  const lastProgressByKey = new Map();
  /** @type {Map<string, { at: number }>} */
  const reportedFailureByKey = new Map();
  /** @type {Map<string, number>} */
  const recentToolErrorByKey = new Map();
  /** @type {Map<string, string>} */
  const activeDailyKeyByItemId = new Map();
  let lastKnownDismissedFailures = [];

  function getProjectRoot() {
    return resolvedPetRoot;
  }
  function getBinDir() {
    return resolvedPetRoot ? path.join(resolvedPetRoot, 'bin') : '';
  }
  function getPetExePath() {
    const binDir = getBinDir();
    if (!binDir) return null;
    const candidate = path.resolve(binDir, 'OrcaPet.exe');
    const expectedDir = path.resolve(binDir);
    if (!candidate.toLowerCase().startsWith(expectedDir.toLowerCase() + path.sep)) {
      return null;
    }
    return candidate;
  }
  function getCfgPath() {
    const binDir = getBinDir();
    return binDir ? path.join(binDir, 'orca-pet.cfg') : '';
  }
  function getUserExitFlagPath() {
    const binDir = getBinDir();
    return binDir ? path.join(binDir, USER_EXIT_FLAG_FILE) : '';
  }
  function hasUserExitFlagOnDisk() {
    const flagPath = getUserExitFlagPath();
    if (!flagPath) return false;
    try {
      return fs.existsSync(flagPath);
    } catch {
      return false;
    }
  }
  function isUserExitSuppressed() {
    return userRequestedStop || hasUserExitFlagOnDisk();
  }
  function markUserRequestedStop(reason = 'panel-stop') {
    userRequestedStop = true;
    const flagPath = getUserExitFlagPath();
    if (!flagPath) return;
    try {
      const dir = path.dirname(flagPath);
      if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
      fs.writeFileSync(flagPath, `reason=${sanitizeCfgToken(reason)}\r\nat=${new Date().toISOString()}\r\n`, 'utf8');
    } catch {
      // best-effort; in-memory userRequestedStop still guards current session
    }
  }
  function clearUserRequestedStop() {
    userRequestedStop = false;
    const flagPath = getUserExitFlagPath();
    if (!flagPath) return;
    try {
      if (fs.existsSync(flagPath)) fs.unlinkSync(flagPath);
    } catch {
      // best-effort
    }
  }
  function isAutoStartEnabled() {
    if (!ignoreDisableAutostartEnv && process.env.ORCA_PET_DISABLE_AUTOSTART === '1') {
      return false;
    }
    const cfgPath = getCfgPath();
    const cfg = cfgPath ? parseCfg(cfgPath) : parseCfg('');
    return parseBool(cfg.AutoStart, true);
  }
  function getSkinsDir() {
    if (!resolvedPetRoot) return '';
    const binSkins = path.join(resolvedPetRoot, 'bin', 'skins');
    if (fs.existsSync(binSkins)) return binSkins;
    const repoSkins = path.join(resolvedPetRoot, 'skins');
    if (fs.existsSync(repoSkins)) return repoSkins;
    return binSkins;
  }
  function getLogsDir() {
    return resolvedPetRoot ? path.join(resolvedPetRoot, 'logs') : '';
  }
  function getDailyStatsPath() {
    return resolvedPetRoot ? path.join(resolvedPetRoot, 'daily-stats.json') : '';
  }
  function getDismissedFailuresPath() {
    if (stateFilePath) return path.join(path.dirname(stateFilePath), DISMISSED_FAILURES_FILE);
    return resolvedPetRoot ? path.join(resolvedPetRoot, DISMISSED_FAILURES_FILE) : '';
  }

  let dailyStats = createFreshDailyStats();

  function ensureTodayStats() {
    const today = getTodayKey();
    if (dailyStats.date !== today) {
      dailyStats = createFreshDailyStats(today);
      const statsPath = getDailyStatsPath();
      if (statsPath) saveDailyStats(statsPath, dailyStats);
    }
  }

  function pruneExpiredFailedItems() {
    const cutoff = Date.now() - FAILED_ITEM_TTL_MS;
    const before = failedItems.length;
    failedItems = failedItems.filter((f) => (Number(f.at) || 0) >= cutoff);
    return failedItems.length !== before;
  }

  function isFailureDismissed(id) {
    if (!id) return false;
    const dismissed = loadDismissedFailures(getDismissedFailuresPath());
    const target = String(id).trim().toLowerCase();
    return dismissed.some((d) => d.id.toLowerCase() === target);
  }

  function recordFailedItem(item, summary, stableSuffix = '') {
    const now = Date.now();
    const errText = stripMarkdown(summary || '执行出错，请查看', 64);
    const runStamp = item.startedAt || now;
    const suffix = stableSuffix ? `:${stableSuffix}` : '';
    const stableId = `${item.id}:${runStamp}${suffix}`;
    if (isFailureDismissed(stableId)) {
      return { entry: null, dismissed: true, duplicate: false };
    }
    const existing = failedItems.find((f) => f.id === stableId);
    if (existing) {
      return { entry: existing, dismissed: false, duplicate: true };
    }
    const entry = {
      id: stableId,
      workspaceName: item.workspaceName || 'Orca',
      agentType: item.agentType || 'agent',
      worktreeId: item.worktreeId || '',
      errorSummary: errText,
      hostLabel: item.hostLabel || '',
      at: now,
    };
    failedItems = [entry, ...failedItems.filter((f) => f.worktreeId !== entry.worktreeId)].slice(0, 3);
    return { entry, dismissed: false, duplicate: false };
  }

  function ensureActiveProgressLoop() {
    if (disposed) return;
    if (activeItems.size > 0 && !activeProgressTimer) {
      // Only runs while at least 1 task is active; stops immediately when idle (0% idle CPU)
      activeProgressTimer = setInterval(() => {
        if (disposed || activeItems.size === 0) {
          stopActiveProgressLoop();
          return;
        }
        void pollActiveTaskProgress();
      }, SUMMARY_POLL_INTERVAL_MS);
    } else if (activeItems.size === 0 && activeProgressTimer) {
      stopActiveProgressLoop();
    }
  }

  function stopActiveProgressLoop() {
    if (activeProgressTimer) {
      clearInterval(activeProgressTimer);
      activeProgressTimer = null;
    }
  }

  // Fallback progress driver for structured chat agents where agent.tool.before does not fire
  async function pollActiveTaskProgress() {
    if (disposed || activeItems.size === 0) return;
    try {
      const worktrees = await queryWorktreePsCli();
      if (!worktrees) return;
      const now = Date.now();
      let changed = false;

      for (const wt of worktrees) {
        if (!wt || !Array.isArray(wt.agents)) continue;
        for (const ag of wt.agents) {
          if (!ag || !isWorkingState(ag.state)) continue;
          const candidates = [ag.terminalId, ag.paneKey, ag.orcaSessionId, ag.sessionId].filter(Boolean);
          let live = null;
          for (const k of candidates) {
            if (activeItems.has(k)) {
              live = activeItems.get(k);
              break;
            }
          }
          if (!live) continue;

          let actionStr = '';
          if (ag.toolName) {
            const arg = typeof ag.toolInput === 'string' ? stripMarkdown(ag.toolInput, 36) : '';
            actionStr = arg ? `${ag.toolName} · ${arg}` : ag.toolName;
            live.toolName = ag.toolName;
          } else if (ag.lastAssistantMessage) {
            actionStr = summarizeLastLine(ag.lastAssistantMessage);
          }

          if (actionStr && pushRecentAction(live, actionStr)) {
            live.updatedAt = now;
            live.lastActivityAt = now;
            recordEvent('progress', live, actionStr);
            changed = true;
          }
        }
      }
      if (changed) scheduleFlush(80);
    } catch {
      // non-fatal
    }
  }

  async function notifyUser(title, body) {
    try {
      await orca.host.call('notifications.show', { title, body });
    } catch {
      orca.log(`[pet-state-bridge] notify: ${title} - ${body}`);
    }
  }

  function scanSkinsCached(skinsDir) {
    if (!skinsDir) return [];
    let sig = skinsDir;
    try {
      if (!fs.existsSync(skinsDir)) {
        cachedSkins = { dir: skinsDir, sig: 'missing', list: [] };
        return [];
      }
      const ovPath = getLocalOverridesPath(skinsDir);
      let ovMtime = 0;
      try { ovMtime = fs.statSync(ovPath).mtimeMs; } catch { /* ignore */ }
      const entries = fs.readdirSync(skinsDir, { withFileTypes: true })
        .filter((d) => d.isDirectory())
        .map((d) => d.name)
        .sort();
      const parts = [String(ovMtime)];
      for (const name of entries) {
        let jMtime = 0;
        try { jMtime = fs.statSync(path.join(skinsDir, name, 'skin.json')).mtimeMs; } catch { /* ignore */ }
        parts.push(`${name}:${jMtime}`);
      }
      sig = parts.join('|');
    } catch {
      return cachedSkins.dir === skinsDir ? cachedSkins.list : [];
    }
    if (cachedSkins.dir === skinsDir && cachedSkins.sig === sig) {
      return cachedSkins.list;
    }
    const list = scanSkins(skinsDir);
    cachedSkins = { dir: skinsDir, sig, list };
    return list;
  }

  function findLatestCrashCached(logsDir, force = false) {
    if (!logsDir) return null;
    const now = Date.now();
    if (!force && cachedLatestCrash.dir === logsDir && now - cachedLatestCrash.checkedAt < 15000) {
      return cachedLatestCrash.file;
    }
    const file = findLatestCrashLog(logsDir);
    cachedLatestCrash = { dir: logsDir, checkedAt: now, file };
    return file;
  }

  function syncCachedProcFromCandidates(candidates) {
    const exePath = getPetExePath();
    if (!exePath) {
      cachedProcInfo = { running: false, pid: null, memoryMb: 0, checkedAt: Date.now() };
      return;
    }
    const exeLower = path.resolve(exePath).toLowerCase();
    const match = Array.isArray(candidates)
      ? candidates.find((c) => c && c.exePath && c.exePath.toLowerCase() === exeLower)
      : null;
    if (match && match.pid) {
      cachedProcInfo = {
        running: true,
        pid: match.pid,
        memoryMb: Number(match.memoryMb) || 0,
        checkedAt: Date.now(),
      };
    } else if (petChild && petChild.pid && !petChild.killed && petChild.exitCode === null) {
      cachedProcInfo = {
        running: true,
        pid: petChild.pid,
        memoryMb: cachedProcInfo.memoryMb || 0,
        checkedAt: Date.now(),
      };
    } else {
      cachedProcInfo = { running: false, pid: null, memoryMb: 0, checkedAt: Date.now() };
    }
  }

  function refreshRuntimeState(force = false) {
    if (disposed) return Promise.resolve();
    const now = Date.now();
    if (bgRefreshPromise) return bgRefreshPromise;
    if (!force && now - lastBgRefreshAt < BG_REFRESH_THROTTLE_MS) {
      return Promise.resolve();
    }
    lastBgRefreshAt = now;
    bgRefreshPromise = (async () => {
      try {
        const candidates = await discoverCandidatesFn();
        if (disposed) return;
        await resolvePaths(true, candidates);
        syncCachedProcFromCandidates(candidates);
      } catch (err) {
        orca.log(`[pet-state-bridge] background refresh failed: ${err && err.message ? err.message : String(err)}`);
      } finally {
        bgRefreshPromise = null;
      }
    })();
    return bgRefreshPromise;
  }

  function scheduleUnexpectedExitRecovery(trigger, ranMs = 0) {
    if (disposed || isUserExitSuppressed() || crashCircuitOpen || zeroExitCircuitOpen) return;
    if (!isAutoStartEnabled()) return;

    const now = Date.now();
    if (ranMs >= stableRunResetMs) {
      unexpectedExitStreak = 0;
      zeroExitTimestamps = [];
    }
    unexpectedExitStreak += 1;

    const exp = Math.min(unexpectedExitStreak - 1, 10);
    const delayMs = Math.min(unexpectedExitMaxBackoffMs, unexpectedExitCooldownMs * (2 ** exp));
    const atMaxBackoff = delayMs >= unexpectedExitMaxBackoffMs;
    const shouldLog = unexpectedExitStreak <= 3 || !atMaxBackoff || (now - lastUnexpectedLogAt >= 60000);
    if (shouldLog) {
      lastUnexpectedLogAt = now;
      const delaySec = Math.max(1, Math.round(delayMs / 1000));
      orca.log(
        `[pet-state-bridge] OrcaPet exited unexpectedly (${trigger}), restarting in ${delaySec}s (attempt=${unexpectedExitStreak}${atMaxBackoff ? ', capped' : ''})...`,
      );
    }

    if (restartTimer) clearTimeout(restartTimer);
    restartTimer = setTimeout(async () => {
      restartTimer = null;
      if (disposed || isUserExitSuppressed() || crashCircuitOpen || zeroExitCircuitOpen) return;
      if (!isAutoStartEnabled()) return;
      const res = await launchPet('unexpected-exit-recovery');
      if (disposed || isUserExitSuppressed() || crashCircuitOpen || zeroExitCircuitOpen) return;
      if (res && res.started) {
        if (res.alreadyRunning) {
          unexpectedExitStreak = 0;
        }
        return;
      }
      if (isAutoStartEnabled()) {
        scheduleUnexpectedExitRecovery(`launch-failed:${(res && res.reason) || 'unknown'}`, 0);
      }
    }, delayMs);
  }

  function ensurePetWatchdog() {
    if (disposed || petWatchdogTimer) return;
    petWatchdogTimer = setInterval(() => {
      void checkPetWatchdog();
    }, watchdogIntervalMs);
  }

  async function checkPetWatchdog() {
    if (disposed) return;
    if (!resolvedPetRoot) return;
    if (launchInFlight || restartTimer) return;

    // Prefer child process exit events: skip external process checks whenever our spawned child is alive.
    if (petChild && petChild.pid && !petChild.killed && petChild.exitCode === null) {
      if (lastPetLaunchAt > 0 && Date.now() - lastPetLaunchAt >= stableRunResetMs) {
        unexpectedExitStreak = 0;
        zeroExitTimestamps = [];
      }
      return;
    }

    const suppressed = isUserExitSuppressed();
    if (!suppressed) {
      if (crashCircuitOpen || zeroExitCircuitOpen) return;
      if (!isAutoStartEnabled()) return;
    }

    const exe = getPetExePath();
    if (!exe || !fs.existsSync(exe)) return;

    // If only the in-memory stop marker remains (the on-disk flag is gone) and a pet we
    // did not spawn is alive, it was relaunched outside the panel (exe double-click /
    // autostart / another launcher). The pet deletes bin/user-exit.flag at startup, so
    // the stale in-memory suppression must not kill watchdog/crash self-healing for the
    // rest of this session.
    if (suppressed) {
      if (!userRequestedStop || hasUserExitFlagOnDisk()) return;
      const external = await queryProcFn(exe);
      if (disposed || launchInFlight || restartTimer) return;
      if (!external || !external.running) return;
      clearUserRequestedStop();
      crashCircuitOpen = false;
      crashTimestamps = [];
      zeroExitCircuitOpen = false;
      zeroExitTimestamps = [];
      unexpectedExitStreak = 0;
      cachedProcInfo = { running: true, pid: external.pid, memoryMb: external.memoryMb || 0, checkedAt: Date.now() };
      orca.log(`[pet-state-bridge] detected externally launched OrcaPet (pid=${external.pid}); cleared stale user-exit suppression, watchdog resumed.`);
      return;
    }

    const info = await queryProcFn(exe);
    if (disposed || launchInFlight || restartTimer || crashCircuitOpen || zeroExitCircuitOpen || isUserExitSuppressed()) return;
    if (info && info.running) {
      cachedProcInfo = { running: true, pid: info.pid, memoryMb: info.memoryMb || 0, checkedAt: Date.now() };
      unexpectedExitStreak = 0;
      zeroExitTimestamps = [];
      return;
    }

    cachedProcInfo = { running: false, pid: null, memoryMb: 0, checkedAt: Date.now() };
    if (!isAutoStartEnabled()) return;
    scheduleUnexpectedExitRecovery('watchdog-missing', 0);
  }

  function setRuntimeInstallState(patch) {
    runtimeInstallState = {
      ...runtimeInstallState,
      ...patch,
      targetDir: managedRuntimeDir,
      updatedAt: Date.now(),
    };
  }

  function findExtractedPetRoot(stageDir) {
    if (isValidPetRoot(stageDir)) return stageDir;
    try {
      const entries = fs.readdirSync(stageDir, { withFileTypes: true }).filter((d) => d.isDirectory());
      if (entries.length === 1) {
        const nested = path.join(stageDir, entries[0].name);
        if (isValidPetRoot(nested)) return nested;
      }
    } catch {
      // ignore
    }
    return '';
  }

  async function ensureManagedRuntime(reason = 'start') {
    if (disposed) return { ok: false, error: 'disposed' };
    if (isValidPetRoot(managedRuntimeDir) && isAvaloniaPetRoot(managedRuntimeDir)) {
      setRuntimeInstallState({ status: 'ready', message: '官方宠物运行时已就绪', error: '' });
      return { ok: true, petRoot: managedRuntimeDir, alreadyInstalled: true };
    }
    if (runtimeInstallInFlight) return runtimeInstallInFlight;

    runtimeInstallInFlight = (async () => {
      let tmpZip = '';
      let stageDir = '';
      let url = '';
      try {
        url = getRuntimeDownloadUrl(pluginVersion, configuredRuntimeDownloadUrl);
        setRuntimeInstallState({
          status: 'downloading',
          message: `正在下载官方宠物运行时 v${pluginVersion}…`,
          error: '',
          url,
        });
        orca.log(`[pet-state-bridge] downloading pet runtime (${reason}) from ${url}`);

        const parentDir = path.dirname(managedRuntimeDir);
        fs.mkdirSync(parentDir, { recursive: true });
        const stamp = `${process.pid}-${Date.now()}`;
        tmpZip = path.join(parentDir, `.orca-pet-runtime-${stamp}.zip`);
        stageDir = path.join(parentDir, `.orca-pet-stage-${stamp}`);

        let fetchErr = null;
        if (typeof fetchFn === 'function') {
          const controller = typeof AbortController === 'function' ? new AbortController() : null;
          const timer = controller ? setTimeout(() => controller.abort(), RUNTIME_DOWNLOAD_TIMEOUT_MS) : null;
          try {
            const res = await fetchFn(url, {
              redirect: 'follow',
              ...(controller ? { signal: controller.signal } : {}),
            });
            if (!res || !res.ok) {
              const statusInfo = res ? `HTTP ${res.status}` : '网络无响应';
              throw new Error(`下载失败（${statusInfo}）：${url}`);
            }
            const buf = Buffer.from(await res.arrayBuffer());
            if (buf.length < 1024) {
              throw new Error(`下载的文件体积异常（${buf.length} bytes），请检查下载地址`);
            }
            fs.writeFileSync(tmpZip, buf);
          } catch (err) {
            fetchErr = err;
          } finally {
            if (timer) clearTimeout(timer);
          }
        } else {
          fetchErr = new Error('当前 Node 运行时不支持 fetch');
        }

        if (fetchErr) {
          const fetchReason = fetchErr && fetchErr.name === 'AbortError'
            ? 'fetch 超时'
            : (fetchErr && fetchErr.message ? fetchErr.message : String(fetchErr));
          orca.log(`[pet-state-bridge] fetch failed (${fetchReason}), falling back to curl.exe...`);
          try {
            if (fs.existsSync(tmpZip)) fs.rmSync(tmpZip, { force: true });
            await curlDownloadFn(url, tmpZip);
          } catch (curlErr) {
            const curlReason = curlErr && curlErr.message ? curlErr.message : String(curlErr);
            throw new Error(`${fetchReason}；${curlReason}`);
          }
        }

        const zipSize = fs.existsSync(tmpZip) ? fs.statSync(tmpZip).size : 0;
        if (zipSize < 1024) {
          throw new Error(`下载的文件体积异常（${zipSize} bytes），请检查下载地址`);
        }

        setRuntimeInstallState({
          status: 'extracting',
          message: '正在解压安装官方宠物运行时…',
          error: '',
          url,
        });
        fs.mkdirSync(stageDir, { recursive: true });
        await extractZipFn(tmpZip, stageDir);

        const extractedRoot = findExtractedPetRoot(stageDir);
        if (!extractedRoot || !isValidPetRoot(extractedRoot)) {
          throw new Error('压缩包中未找到 bin\\OrcaPet.exe，请确认 release 资产完整');
        }

        if (fs.existsSync(managedRuntimeDir)) {
          fs.rmSync(managedRuntimeDir, { recursive: true, force: true });
        }
        try {
          fs.renameSync(extractedRoot, managedRuntimeDir);
        } catch {
          fs.cpSync(extractedRoot, managedRuntimeDir, { recursive: true, force: true });
        }

        if (!isValidPetRoot(managedRuntimeDir)) {
          throw new Error(`安装目录缺少 bin\\OrcaPet.exe：${managedRuntimeDir}`);
        }

        setRuntimeInstallState({
          status: 'ready',
          message: `已自动安装官方宠物运行时 v${pluginVersion}`,
          error: '',
          url,
        });
        orca.log(`[pet-state-bridge] installed pet runtime -> ${managedRuntimeDir}`);
        return { ok: true, petRoot: managedRuntimeDir };
      } catch (err) {
        const errMsg = err && err.name === 'AbortError'
          ? '下载超时（请检查网络或在设置中配置镜像下载地址）'
          : (err && err.message ? err.message : String(err));
        setRuntimeInstallState({
          status: 'error',
          message: '',
          error: errMsg,
          url,
        });
        orca.log(`[pet-state-bridge] runtime auto-install failed: ${errMsg}`);
        return { ok: false, error: errMsg };
      } finally {
        try { if (tmpZip && fs.existsSync(tmpZip)) fs.rmSync(tmpZip, { force: true }); } catch { /* ignore */ }
        try { if (stageDir && fs.existsSync(stageDir)) fs.rmSync(stageDir, { recursive: true, force: true }); } catch { /* ignore */ }
        runtimeInstallInFlight = null;
      }
    })();

    return runtimeInstallInFlight;
  }

  async function launchPet(reason) {
    if (disposed) return { started: false, reason: 'disposed' };
    if (launchInFlight) return launchInFlight;
    launchInFlight = (async () => {
      try {
        if (!getPetExePath()) {
          await resolvePaths(true);
        }
        let exe = getPetExePath();
        const allowAutoInstall = reason === 'orca-autostart' || reason === 'panel-start' || reason === 'panel-restart';
        if ((!exe || !fs.existsSync(exe)) && allowAutoInstall && petRootSource !== 'multiple-candidates') {
          const dl = await ensureManagedRuntime(reason);
          if (!dl.ok) {
            return { started: false, reason: 'runtime_download_failed', error: dl.error };
          }
          await resolvePaths(false);
          exe = getPetExePath();
        }
        if (!exe || !fs.existsSync(exe)) {
          orca.log(`[pet-state-bridge] OrcaPet.exe not found (petRoot="${resolvedPetRoot || '(unresolved)'}", source="${petRootSource}")`);
          return { started: false, reason: 'exe_missing' };
        }

        if (isUserExitSuppressed()) {
          return { started: false, reason: 'user_stopped' };
        }

        ensureCfgStatePathAligned();

        const existing = await queryProcFn(exe);
        if (existing.running) {
          cachedProcInfo = { running: true, pid: existing.pid, memoryMb: existing.memoryMb || 0, checkedAt: Date.now() };
          return { started: true, alreadyRunning: true, pid: existing.pid };
        }

        if (isUserExitSuppressed()) {
          return { started: false, reason: 'user_stopped' };
        }

        const child = spawnFn(exe, [], {
          cwd: getBinDir(),
          detached: false,
          windowsHide: false,
          stdio: 'ignore',
        });
        petChild = child;
        lastPetLaunchAt = Date.now();
        cachedProcInfo = { running: true, pid: child.pid || null, memoryMb: 0, checkedAt: Date.now() };
        orca.log(`[pet-state-bridge] launched OrcaPet.exe (${reason}) pid=${child.pid}`);

        child.on('error', (err) => {
          if (petChild === child) {
            petChild = null;
            cachedProcInfo = { running: false, pid: null, memoryMb: 0, checkedAt: Date.now() };
          }
          orca.log(`[pet-state-bridge] OrcaPet process error: ${err && err.message ? err.message : String(err)}`);
        });

        child.on('exit', async (code) => {
          const ranMs = lastPetLaunchAt > 0 ? Math.max(0, Date.now() - lastPetLaunchAt) : 0;
          if (petChild === child) {
            petChild = null;
            cachedProcInfo = { running: false, pid: null, memoryMb: 0, checkedAt: Date.now() };
            cachedLatestCrash.checkedAt = 0;
          }
          if (disposed) return;

          if (isUserExitSuppressed()) {
            userRequestedStop = true;
            orca.log(`[pet-state-bridge] OrcaPet exited by user (code=${code}), not restarting.`);
            return;
          }

          if (code === 0) {
            if (!isAutoStartEnabled()) {
              orca.log(`[pet-state-bridge] OrcaPet exited normally (code=${code}), AutoStart disabled, not restarting.`);
              return;
            }
            const now = Date.now();
            if (ranMs >= stableRunResetMs) zeroExitTimestamps = [];
            zeroExitTimestamps = zeroExitTimestamps.filter((ts) => now - ts <= ZERO_EXIT_WINDOW_MS);
            zeroExitTimestamps.push(now);
            if (zeroExitTimestamps.length > MAX_ZERO_EXIT_RESTARTS_IN_WINDOW) {
              zeroExitCircuitOpen = true;
              zeroExitTimestamps = [];
              orca.log(
                `[pet-state-bridge] code=0 auto-restart limit reached (${MAX_ZERO_EXIT_RESTARTS_IN_WINDOW} in 30m), stopping auto-restart. Another OrcaPet instance may hold the single-instance guard.`,
              );
              await notifyUser(
                'Orca Pet 反复以 0 码退出',
                `30 分钟内正常退出后自动重启超过 ${MAX_ZERO_EXIT_RESTARTS_IN_WINDOW} 次，已停止自动重启。若本机另有一份 OrcaPet 在运行，请只保留一份。`,
              );
              return;
            }
            scheduleUnexpectedExitRecovery('exit-code-0', ranMs);
            return;
          }

          const now = Date.now();
          crashTimestamps = crashTimestamps.filter((ts) => now - ts <= CRASH_WINDOW_MS);
          crashTimestamps.push(now);

          if (crashTimestamps.length > MAX_CRASHES_IN_WINDOW) {
            crashCircuitOpen = true;
            const latestLog = findLatestCrashCached(getLogsDir(), true) || getLogsDir();
            orca.log(`[pet-state-bridge] crash limit reached (${crashTimestamps.length} in 10m), stopping auto-restart.`);
            await notifyUser(
              'Orca Pet 异常退出过多',
              `10 分钟内异常退出超过 ${MAX_CRASHES_IN_WINDOW} 次，已停止自动重启。日志：${latestLog}`,
            );
            return;
          }

          orca.log(`[pet-state-bridge] OrcaPet crashed (code=${code}), restarting in ${Math.max(1, Math.round(crashRestartDelayMs / 1000))}s (${crashTimestamps.length}/${MAX_CRASHES_IN_WINDOW})...`);
          if (restartTimer) clearTimeout(restartTimer);
          restartTimer = setTimeout(() => {
            restartTimer = null;
            if (!disposed && !isUserExitSuppressed()) {
              void launchPet('crash-recovery');
            }
          }, crashRestartDelayMs);
        });

        return { started: true, pid: child.pid };
      } catch (err) {
        orca.log(`[pet-state-bridge] launchPet failed: ${err && err.message ? err.message : String(err)}`);
        return { started: false, reason: err && err.message ? err.message : String(err) };
      } finally {
        launchInFlight = null;
      }
    })();
    return launchInFlight;
  }

  async function stopPetByUser() {
    markUserRequestedStop('panel-stop');
    if (restartTimer) {
      clearTimeout(restartTimer);
      restartTimer = null;
    }
    let pid = petChild && petChild.pid ? petChild.pid : null;
    if (!pid) {
      const info = await queryProcFn(getPetExePath());
      if (info && info.pid) pid = info.pid;
    }
    await killProcFn(pid, getPetExePath());
    petChild = null;
    cachedProcInfo = { running: false, pid: null, memoryMb: 0, checkedAt: Date.now() };
    return { stopped: true };
  }

  function ensureCfgStatePathAligned() {
    if (!resolvedPetRoot || !stateFilePath) return false;
    const cfgPath = getCfgPath();
    if (!cfgPath) return false;
    try {
      const cfg = parseCfg(cfgPath);
      const defaultForRoot = path.resolve(path.join(resolvedPetRoot, 'state.json'));
      const targetState = path.resolve(stateFilePath);
      const currentPetState = cfg.StateFilePath && cfg.StateFilePath.trim()
        ? path.resolve(cfg.StateFilePath.trim())
        : defaultForRoot;
      if (currentPetState.toLowerCase() === targetState.toLowerCase()) {
        return false;
      }
      const desiredCfgVal = targetState.toLowerCase() === defaultForRoot.toLowerCase()
        ? ''
        : targetState;
      writeCfg(cfgPath, { StateFilePath: desiredCfgVal });
      orca.log(`[pet-state-bridge] aligned cfg StateFilePath -> ${targetState}`);
      return true;
    } catch (err) {
      orca.log(`[pet-state-bridge] align cfg StateFilePath failed: ${err && err.message ? err.message : String(err)}`);
      return false;
    }
  }

  async function persistHealedSettings(nextRoot, nextStateCfg) {
    if (!nextRoot || !orca.settings || typeof orca.settings.set !== 'function') return;
    if (isPersistingSettings) return;
    isPersistingSettings = true;
    try {
      await orca.settings.set({
        petRoot: nextRoot,
        stateFilePath: nextStateCfg || '',
      });
      configuredPetRoot = nextRoot;
      configuredStateFilePath = nextStateCfg || '';
    } catch {
      // non-fatal if host restricts settings.set
    } finally {
      isPersistingSettings = false;
    }
  }

  async function resolvePaths(preferDiscovery = true, prediscoveredCandidates = null) {
    let nextRoot = '';
    let source = 'unresolved';
    let discardedOldRoot = '';
    discoveredCandidates = [];

    const candidates = Array.isArray(prediscoveredCandidates)
      ? prediscoveredCandidates
      : (preferDiscovery ? await discoverCandidatesFn() : []);
    discoveredCandidates = candidates;
    const runningAvalonia = candidates.filter((c) => c.isAvalonia);
    const staticFallback = pickStaticFallbackPetRoot({
      provenanceRoot: discoverInstallProvenancePetRoot(pluginRoot),
      siblingRoot: normalizePetRoot(path.resolve(pluginRoot, '..')),
      managedRoot: managedRuntimeDir,
    });

    if (configuredPetRoot) {
      const candidate = normalizePetRoot(configuredPetRoot);
      const hasExe = isValidPetRoot(candidate);
      const isAv = Boolean(hasExe && isAvaloniaPetRoot(candidate));

      if (hasExe && isAv) {
        nextRoot = candidate;
        source = 'setting';
      } else {
        const dropReason = !hasExe
          ? 'missing bin/OrcaPet.exe'
          : 'non-Avalonia directory (missing OrcaPet.Core.dll / Avalonia.Base.dll)';
        discardedOldRoot = candidate;
        if (runningAvalonia.length === 1) {
          nextRoot = runningAvalonia[0].root;
          source = 'running-process-avalonia';
          orca.log(`[pet-state-bridge] discarding configured petRoot="${candidate}" (${dropReason}); auto-corrected to running Avalonia root="${nextRoot}".`);
        } else if (runningAvalonia.length > 1) {
          source = 'multiple-candidates';
          orca.log(`[pet-state-bridge] discarding configured petRoot="${candidate}" (${dropReason}); found ${runningAvalonia.length} running Avalonia candidates.`);
        } else if (staticFallback && staticFallback.isAvalonia) {
          nextRoot = staticFallback.root;
          source = staticFallback.source;
          orca.log(`[pet-state-bridge] discarding configured petRoot="${candidate}" (${dropReason}); auto-corrected to ${source} root="${nextRoot}".`);
        } else if (hasExe) {
          // No Avalonia found anywhere; keep valid non-Avalonia setting only as last resort
          nextRoot = candidate;
          source = 'setting';
          discardedOldRoot = '';
          orca.log(`[pet-state-bridge] configured petRoot="${candidate}" is non-Avalonia, keeping as fallback since no Avalonia instance was found.`);
        } else {
          orca.log(`[pet-state-bridge] discarding invalid configured petRoot="${candidate}" (${dropReason}).`);
        }
      }
    }

    if (!nextRoot && source !== 'multiple-candidates' && preferDiscovery) {
      if (runningAvalonia.length === 1) {
        nextRoot = runningAvalonia[0].root;
        source = candidates.length > 1 ? 'running-process-avalonia' : 'running-process';
      } else if (runningAvalonia.length > 1) {
        source = 'multiple-candidates';
      } else if (candidates.length === 1) {
        nextRoot = candidates[0].root;
        source = 'running-process';
      } else if (candidates.length > 1) {
        source = 'multiple-candidates';
      }
    }

    if (!nextRoot && source !== 'multiple-candidates' && staticFallback) {
      nextRoot = staticFallback.root;
      source = staticFallback.source;
    }

    resolvedPetRoot = nextRoot;
    petRootSource = source;

    let effectiveConfiguredState = configuredStateFilePath;
    if (effectiveConfiguredState) {
      const resolvedCfgState = path.resolve(effectiveConfiguredState);
      const insideDiscardedOld = Boolean(
        discardedOldRoot
        && resolvedCfgState.toLowerCase().startsWith(`${discardedOldRoot.toLowerCase()}${path.sep}`),
      );
      const parentExists = fs.existsSync(path.dirname(resolvedCfgState));
      if (insideDiscardedOld || !parentExists) {
        orca.log(`[pet-state-bridge] ignoring stale stateFilePath="${resolvedCfgState}" (${insideDiscardedOld ? 'under discarded petRoot' : 'parent directory missing'}).`);
        effectiveConfiguredState = '';
        if (insideDiscardedOld) {
          configuredStateFilePath = '';
        }
      }
    }

    if (effectiveConfiguredState) {
      stateFilePath = path.resolve(effectiveConfiguredState);
    } else if (resolvedPetRoot) {
      stateFilePath = path.join(resolvedPetRoot, 'state.json');
    } else {
      stateFilePath = '';
    }

    // Only cache explicit setting or install-provenance; never pin empty settings on passive discovery
    if (resolvedPetRoot && (source === 'setting' || source === 'install-provenance')) {
      saveCachedPetRoot(resolvedPetRoot);
    }

    const statsPath = getDailyStatsPath();
    if (statsPath) {
      dailyStats = loadDailyStats(statsPath);
    }
  }

  async function loadSettings(preferDiscovery = true) {
    try {
      const res = await orca.settings.get();
      configuredPetRoot = res && typeof res.petRoot === 'string' ? res.petRoot.trim() : '';
      configuredStateFilePath = res && typeof res.stateFilePath === 'string' ? res.stateFilePath.trim() : '';
      configuredRuntimeDownloadUrl = res && typeof res.runtimeDownloadUrl === 'string' ? res.runtimeDownloadUrl.trim() : '';
      const rawEnvs = res && typeof res.remoteEnvironments === 'string' ? res.remoteEnvironments : '';
      remoteEnvironments = rawEnvs
        .split(/[,，]/)
        .map((s) => s.trim())
        .filter((s) => SAFE_ENV_NAME_RE.test(s));
    } catch {
      configuredPetRoot = '';
      configuredStateFilePath = '';
      configuredRuntimeDownloadUrl = '';
      remoteEnvironments = [];
    }
    await resolvePaths(preferDiscovery);
  }

  function writeStateAtomic() {
    if (disposed || !stateFilePath) return;
    ensureTodayStats();
    try {
      const dir = path.dirname(stateFilePath);
      if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
      const list = [...activeItems.values(), ...remoteActiveItems.values()].sort(
        (a, b) => (b.startedAt || b.updatedAt || 0) - (a.startedAt || a.updatedAt || 0),
      );
      // Prune failed items older than 30 min
      pruneExpiredFailedItems();

      const payload = {
        version: 4,
        source: 'orca-plugin',
        updatedAt: Date.now(),
        totalWorktrees,
        activeItems: list,
        failedItems,
        remoteOffline: Array.from(remoteOfflineSet),
        lastEvent,
        attention: attentionState,
        dailyReport: toPublicDailyReport(dailyStats),
      };
      const tmpPath = `${stateFilePath}.tmp.${process.pid}`;
      fs.writeFileSync(tmpPath, JSON.stringify(payload, null, 2), 'utf8');
      fs.renameSync(tmpPath, stateFilePath);
    } catch (err) {
      orca.log(`[pet-state-bridge] write state failed: ${err && err.message ? err.message : String(err)}`);
    }
  }

  function scheduleFlush(delayMs = 120) {
    if (disposed) return;
    if (flushTimer) clearTimeout(flushTimer);
    flushTimer = setTimeout(() => {
      flushTimer = null;
      writeStateAtomic();
    }, delayMs);
  }

  function resolveWorkspaceInfo(wsId, fallbackName) {
    if (wsId && workspacesById.has(wsId)) {
      return workspacesById.get(wsId);
    }
    return {
      id: wsId || '',
      name: fallbackName || 'Orca 工作区',
      hostId: 'local',
      hostLabel: '',
      unread: false,
    };
  }

  async function refreshWorkspaces() {
    try {
      const res = await orca.host.call('workspace.list', { includeStatus: true });
      if (!res || !Array.isArray(res.workspaces)) {
        orca.log('[pet-state-bridge] workspace.list returned invalid payload, skipping reconcile.');
        return null;
      }
      const list = res.workspaces;
      totalWorktrees = list.length;
      workspacesById.clear();
      let unreadCount = 0;
      const permissionItems = [];

      for (const ws of list) {
        if (!ws || !ws.id) continue;
        const wsName = ws.name || ws.project || path.basename(ws.path || '') || '未命名工作区';
        const hostId = ws.hostId || 'local';
        const hostLabel = resolveHostLabel(hostId);
        const unread = Boolean(ws.status && ws.status.unread);
        workspacesById.set(ws.id, {
          id: ws.id,
          name: wsName,
          path: ws.path || '',
          kind: ws.kind || 'worktree',
          hostId,
          hostLabel,
          unread,
        });
        if (ws.status) {
          if (unread) unreadCount += 1;
          if (ws.status.state === 'permission') {
            permissionItems.push({ workspaceId: ws.id, workspaceName: wsName, agentType: 'agent', hostLabel });
          }
        }
      }

      // Update unread & hostLabel on live active items
      for (const item of activeItems.values()) {
        if (item.worktreeId && workspacesById.has(item.worktreeId)) {
          const info = workspacesById.get(item.worktreeId);
          item.hasUnread = info.unread;
          item.hostId = info.hostId;
          item.hostLabel = info.hostLabel;
        }
      }

      attentionState.unreadCount = unreadCount;
      attentionState.permissionItems = permissionItems;
      return list;
    } catch (err) {
      orca.log(`[pet-state-bridge] workspace.list failed: ${err && err.message ? err.message : String(err)}`);
      return null;
    }
  }

  async function syncWorkspaceAgents(ws) {
    if (!ws || !ws.id) return;
    const wsInfo = resolveWorkspaceInfo(ws.id, ws.name);
    try {
      const res = await orca.host.call('agents.list', { workspaceId: ws.id });
      const agents = res && Array.isArray(res.agents) ? res.agents : [];
      let addedAny = false;
      const liveKeysInWs = new Set();
      for (let idx = 0; idx < agents.length; idx += 1) {
        const ag = agents[idx];
        if (!ag) continue;
        // Prefer stable terminalId/paneKey first so progress polling and active map share the same key
        const key = ag.terminalId || ag.paneKey || ag.sessionId || ag.orcaSessionId || `${ws.id}:idx:${idx}`;
        const agentType = ag.agent || 'agent';
        const title = stripMarkdown((ag.task && ag.task.title) || ag.title || '', 64);
        agentMetaCache.set(key, { agentType, title });
        if (ag.terminalId) agentMetaCache.set(ag.terminalId, { agentType, title });

        if (isWorkingState(ag.state)) {
          addedAny = true;
          liveKeysInWs.add(key);
          const prev = activeItems.get(key);
          const started = (prev && prev.startedAt) || ag.stateStartedAt || Date.now();
          const newItem = {
            id: key,
            workspaceName: wsInfo.name,
            botName: wsInfo.name,
            hostId: wsInfo.hostId,
            hostLabel: wsInfo.hostLabel,
            hasUnread: wsInfo.unread,
            agentType,
            state: ag.state,
            title,
            toolName: (prev && prev.toolName) || '',
            lastAction: (prev && prev.lastAction) || '',
            recentActions: prev && Array.isArray(prev.recentActions) ? [...prev.recentActions] : [],
            worktreeId: ws.id,
            startedAt: started,
            updatedAt: (prev && prev.updatedAt) || started,
            lastActivityAt: (prev && prev.lastActivityAt) || started,
          };
          if (newItem.recentActions.length === 0 && title) pushRecentAction(newItem, title);
          activeItems.set(key, newItem);
        }
      }
      // Reconcile: remove stale local items in this workspace that are no longer working
      for (const [k, existing] of Array.from(activeItems.entries())) {
        if (existing.worktreeId === ws.id && !liveKeysInWs.has(k) && !k.startsWith('remote:')) {
          activeItems.delete(k);
          activeDailyKeyByItemId.delete(k);
        }
      }
      // Remote machine fallback: if workspace.list reports status.state === 'working' on remote host but agents.list didn't return rows
      if (!addedAny && ws.status && ws.status.state === 'working' && wsInfo.hostLabel) {
        const key = `remote:${ws.id}`;
        const now = (ws.status && ws.status.lastActivityAt) || Date.now();
        activeItems.set(key, {
          id: key,
          workspaceName: wsInfo.name,
          botName: wsInfo.name,
          hostId: wsInfo.hostId,
          hostLabel: wsInfo.hostLabel,
          hasUnread: wsInfo.unread,
          agentType: 'remote',
          state: 'working',
          title: '远端工作区运行中',
          toolName: '',
          lastAction: '远端工作区运行中',
          recentActions: ['远端工作区运行中'],
          worktreeId: ws.id,
          startedAt: now,
          updatedAt: now,
          lastActivityAt: now,
        });
      }
    } catch {
      // ignore closed workspace
    }
  }

  async function refreshBotItems(force = false) {
    const now = Date.now();
    if (!force && now - lastItemsSyncAt < 20000) return;
    lastItemsSyncAt = now;
    try {
      if (shouldRefreshBotList(now, lastBotListSyncAt)) {
        const bots = await queryBotListCli();
        const cache = updateBotListCache(cachedBotNames, lastBotListSyncAt, bots, now);
        cachedBotNames = cache.names;
        lastBotListSyncAt = cache.syncAt;
      }
      const items = await queryBotItemsCli(cachedBotNames);
      if (!items) return;
      attentionState.needsYou = buildNeedsYouEntries(items);
    } catch {
      // non-fatal
    }
  }

  async function pollRemoteEnvironments() {
    if (disposed || remoteEnvironments.length === 0) return;
    let anySuccess = false;
    let changed = false;
    const now = Date.now();

    for (const envName of remoteEnvironments) {
      const worktrees = await queryWorktreePsCli(['--environment', envName, '--since', '1d']);
      if (!worktrees) {
        // Remote unreachable: purge stale ghost tasks after REMOTE_STALE_MS and mark offline
        const lastOk = remoteLastSuccessAt.get(envName) || 0;
        const prefix = `remote:${envName}:`;
        if (lastOk === 0 || now - lastOk >= REMOTE_STALE_MS) {
          let purged = 0;
          for (const k of Array.from(remoteActiveItems.keys())) {
            if (k.startsWith(prefix)) {
              remoteActiveItems.delete(k);
              purged += 1;
            }
          }
          if (!remoteOfflineSet.has(envName)) {
            remoteOfflineSet.add(envName);
            changed = true;
          }
          if (purged > 0) {
            orca.log(`[pet-state-bridge] remote ${envName} unreachable >3m, cleared ${purged} ghost task(s).`);
            changed = true;
          }
        }
        continue;
      }

      anySuccess = true;
      remoteLastSuccessAt.set(envName, now);
      if (remoteOfflineSet.delete(envName)) changed = true;
      const seenKeys = new Set();

      for (const wt of worktrees) {
        if (!wt) continue;
        const wsName = wt.displayName || wt.bot || wt.repo || '远程工作区';
        const botName = wt.bot || wsName;
        const wtId = wt.worktreeId || '';
        const wtUnread = Boolean(wt.unread);
        const remoteDailyKey = resolveRemoteDailySessionKey(envName, wtId, wsName);

        let hasActiveAgent = false;
        if (Array.isArray(wt.agents)) {
          for (const ag of wt.agents) {
            if (!ag || !isWorkingState(ag.state)) continue;
            hasActiveAgent = true;
            const rawId = ag.terminalId || ag.paneKey || ag.orcaSessionId || ag.sessionId || `${wtId}:agent`;
            const key = `remote:${envName}:${rawId}`;
            seenKeys.add(key);

            const prev = remoteActiveItems.get(key);
            const startedAt = (prev && prev.startedAt) || ag.stateStartedAt || (ag.mainAgent && ag.mainAgent.stateStartedAt) || now;
            const updatedAt = ag.updatedAt || now;
            const title = stripMarkdown(ag.taskTitle || ag.displayName || ag.conversationName || '', 64);

            let actionStr = '';
            if (ag.toolName) {
              const arg = typeof ag.toolInput === 'string' ? stripMarkdown(ag.toolInput, 36) : '';
              actionStr = arg ? `${ag.toolName} · ${arg}` : ag.toolName;
            } else if (ag.lastAssistantMessage) {
              actionStr = summarizeLastLine(ag.lastAssistantMessage);
            } else if (title) {
              actionStr = title;
            }

            const item = {
              id: key,
              workspaceName: wsName,
              botName,
              hostId: envName,
              hostLabel: envName,
              hasUnread: wtUnread || Boolean(ag.activity && ag.activity.unread),
              agentType: ag.agentType || ag.agent || 'agent',
              state: ag.state,
              title,
              toolName: ag.toolName || '',
              lastAction: (prev && prev.lastAction) || '',
              recentActions: prev && Array.isArray(prev.recentActions) ? [...prev.recentActions] : [],
              worktreeId: wtId,
              startedAt,
              updatedAt,
              lastActivityAt: updatedAt,
            };

            const actionUpdated = actionStr ? pushRecentAction(item, actionStr) : false;
            remoteActiveItems.set(key, item);

            if (!prev) {
              ensureTodayStats();
              if (recordDailySessionStart(dailyStats, remoteDailyKey)) {
                saveDailyStats(getDailyStatsPath(), dailyStats);
              }
              recordEvent('started', item, actionStr || title);
              changed = true;
            } else if (actionUpdated) {
              recordEvent('progress', item, actionStr);
              changed = true;
            } else if (prev.hasUnread !== item.hasUnread) {
              changed = true;
            }
          }
        }

        if (!hasActiveAgent && isWorkingState(wt.status)) {
          const key = `remote:${envName}:wt:${wtId}`;
          seenKeys.add(key);
          const prev = remoteActiveItems.get(key);
          if (!prev) {
            const startedAt = wt.lastActivityAt || now;
            const item = {
              id: key,
              workspaceName: wsName,
              botName,
              hostId: envName,
              hostLabel: envName,
              hasUnread: wtUnread,
              agentType: 'remote',
              state: 'working',
              title: '远端工作区运行中',
              toolName: '',
              lastAction: '远端工作区运行中',
              recentActions: ['远端工作区运行中'],
              worktreeId: wtId,
              startedAt,
              updatedAt: startedAt,
              lastActivityAt: startedAt,
            };
            remoteActiveItems.set(key, item);
            ensureTodayStats();
            if (recordDailySessionStart(dailyStats, remoteDailyKey)) {
              saveDailyStats(getDailyStatsPath(), dailyStats);
            }
            recordEvent('started', item, '远端工作区运行中');
            changed = true;
          }
        }
      }

      // Remove remote items that finished
      const prefix = `remote:${envName}:`;
      for (const [k, prev] of Array.from(remoteActiveItems.entries())) {
        if (k.startsWith(prefix) && !seenKeys.has(k)) {
          remoteActiveItems.delete(k);
          const finishDailyKey = resolveRemoteDailySessionKey(envName, prev.worktreeId, prev.workspaceName || k);
          ensureTodayStats();
          if (recordDailySessionCompleted(dailyStats, finishDailyKey, prev.startedAt || now, now)) {
            saveDailyStats(getDailyStatsPath(), dailyStats);
          }
          recordEvent('finished', prev, prev.title || '');
          changed = true;
        }
      }
    }

    if (anySuccess) {
      remoteFailStreak = 0;
    } else {
      remoteFailStreak = Math.min(remoteFailStreak + 1, 4);
    }

    if (changed) {
      writeStateAtomic();
    }
  }

  function scheduleRemotePoll() {
    if (disposed) return;
    if (remotePollTimer) clearTimeout(remotePollTimer);
    let delayMs;
    if (remoteFailStreak > 0) {
      delayMs = Math.min(REMOTE_MAX_BACKOFF_MS, REMOTE_IDLE_POLL_MS * Math.pow(2, remoteFailStreak - 1));
    } else {
      delayMs = remoteActiveItems.size > 0 ? REMOTE_ACTIVE_POLL_MS : REMOTE_IDLE_POLL_MS;
    }
    remotePollTimer = setTimeout(async () => {
      if (disposed) return;
      try {
        await pollRemoteEnvironments();
      } finally {
        scheduleRemotePoll();
      }
    }, delayMs);
  }

  async function initialSync() {
    const workspaces = await refreshWorkspaces();
    if (Array.isArray(workspaces)) {
      const workingWorkspaces = workspaces.filter(
        (ws) => ws && ws.id && ws.status && (ws.status.state === 'working' || ws.status.state === 'permission'),
      );
      for (const ws of workingWorkspaces) {
        await syncWorkspaceAgents(ws);
      }
    }
    await refreshBotItems(true);
    await pollRemoteEnvironments();
    ensureActiveProgressLoop();
    writeStateAtomic();
    orca.log(`[pet-state-bridge] ready -> ${stateFilePath} (${activeItems.size} local + ${remoteActiveItems.size} remote active / ${totalWorktrees} workspaces / ${attentionState.needsYou.length} needs-you)`);
  }

  function recordEvent(type, item, detail) {
    eventSeq += 1;
    lastEvent = {
      id: `evt_${Date.now()}_${eventSeq}`,
      type,
      workspaceName: item.workspaceName,
      agentType: item.agentType,
      toolName: item.toolName || '',
      worktreeId: item.worktreeId || '',
      hostLabel: item.hostLabel || '',
      title: stripMarkdown(detail || item.lastAction || item.title || '', 64),
      at: Date.now(),
    };
  }

  function findActiveItemByTerminalOrWorkspace(terminalId, workspaceId) {
    if (terminalId && activeItems.has(terminalId)) return activeItems.get(terminalId);
    for (const item of activeItems.values()) {
      if (terminalId && item.id === terminalId) return item;
      if (workspaceId && item.worktreeId === workspaceId) return item;
    }
    return null;
  }

  await loadSettings(false);

  const disposables = [];

  if (orca.panels && typeof orca.panels.handle === 'function') {
    orca.panels.handle('pet.getState', async (input) => {
      const wantSyncRefresh = Boolean(input && typeof input === 'object' && input.refresh === true);
      if (wantSyncRefresh) {
        await refreshRuntimeState(true);
      } else {
        // Trigger lightweight background refresh without blocking panel RPC
        void refreshRuntimeState(false);
      }
      ensureTodayStats();

      // Single resolved root snapshot used consistently for process, cfg, skins, logs, and paths
      const activeRoot = resolvedPetRoot;
      const binDir = activeRoot ? path.join(activeRoot, 'bin') : '';
      const exePath = binDir ? path.resolve(binDir, 'OrcaPet.exe') : '';
      const cfgPath = binDir ? path.join(binDir, 'orca-pet.cfg') : '';
      const skinsDir = getSkinsDir();
      const logsDir = activeRoot ? path.join(activeRoot, 'logs') : '';

      const cfg = cfgPath ? parseCfg(cfgPath) : parseCfg('');
      const hasExe = Boolean(exePath && fs.existsSync(exePath));
      const proc = hasExe
        ? {
          running: Boolean(cachedProcInfo.running),
          pid: cachedProcInfo.pid,
          memoryMb: Number(cachedProcInfo.memoryMb) || 0,
        }
        : { running: false, pid: null, memoryMb: 0 };

      if (!proc.running) {
        if (!activeRoot) {
          proc.reason = petRootSource === 'multiple-candidates'
            ? '检测到多个宠物候选，请在下方选择'
            : '未解析到宠物安装目录';
        } else if (!hasExe) {
          proc.reason = `找不到 exe（${exePath}）`;
        } else {
          const other = discoveredCandidates.find(
            (c) => c.exePath && c.exePath.toLowerCase() !== exePath.toLowerCase(),
          );
          proc.reason = other
            ? `进程路径不匹配（当前运行中为 PID ${other.pid || '?'}：${other.root}）`
            : '进程未启动';
        }
      }

      const skins = skinsDir ? scanSkinsCached(skinsDir) : [];
      const latestCrash = logsDir ? findLatestCrashCached(logsDir, wantSyncRefresh) : null;
      const defaultStateForRoot = activeRoot ? path.join(activeRoot, 'state.json') : '';
      const petStatePath = cfg.StateFilePath && cfg.StateFilePath.trim()
        ? path.resolve(cfg.StateFilePath.trim())
        : (defaultStateForRoot ? path.resolve(defaultStateForRoot) : '');
      const pluginStatePath = stateFilePath ? path.resolve(stateFilePath) : '';
      const statePathMismatch = Boolean(
        activeRoot && petStatePath && pluginStatePath && petStatePath.toLowerCase() !== pluginStatePath.toLowerCase(),
      )
        ? { pluginPath: pluginStatePath, petPath: petStatePath }
        : null;

      pruneExpiredFailedItems();
      const loadedDismissed = tryLoadDismissedFailures(getDismissedFailuresPath());
      if (loadedDismissed.ok) {
        lastKnownDismissedFailures = loadedDismissed.items;
      }
      const dismissedFailures = lastKnownDismissedFailures;
      const dismissedIdSet = new Set(dismissedFailures.map((d) => d.id.toLowerCase()));
      const pendingFailures = failedItems.filter((f) => !dismissedIdSet.has(String(f.id || '').toLowerCase()));

      return {
        cfg: {
          skinId: cfg.Skin || 'orca',
          countStyle: (cfg.CountStyle || 'A').toUpperCase(),
          panelTheme: (cfg.PanelTheme || 'orca').toLowerCase(),
          privacyMode: parseBool(cfg.PrivacyMode, false),
          autoDndFullscreen: parseBool(cfg.AutoDndFullscreen, true),
          manualDnd: parseBool(cfg.ManualDnd, false),
          stuckMinutes: Number(cfg.StuckMinutes) || 10,
          autoStart: parseBool(cfg.AutoStart, true),
          autoSwitch: parseBool(cfg.AutoSwitch, true),
          miniMode: parseBool(cfg.MiniMode, false),
          minDwellSeconds: Number(cfg.MinDwellSeconds) || 9,
          fallbackPollSeconds: Number(cfg.FallbackPollSeconds) || 60,
          showStartToast: parseBool(cfg.ShowStartToast, true),
          showProgressToast: parseBool(cfg.ShowProgressToast, true),
          showFinishToast: parseBool(cfg.ShowFinishToast, true),
        },
        paths: {
          petRoot: activeRoot || configuredPetRoot || '',
          petRootResolved: Boolean(activeRoot),
          petRootSource,
          candidates: discoveredCandidates,
          stateFilePath: pluginStatePath,
          petStatePath,
          cfgPath,
          isAligned: Boolean(activeRoot && !statePathMismatch),
        },
        skins,
        process: proc,
        dailyReport: toPublicDailyReport(dailyStats),
        failures: {
          pending: pendingFailures,
          dismissed: dismissedFailures,
        },
        statePathMismatch,
        crashCircuitOpen,
        latestCrash,
        runtimeInstall: { ...runtimeInstallState },
      };
    });

    orca.panels.handle('pet.alignPaths', async (input) => {
      const data = input && typeof input === 'object' ? input : {};
      const inputRoot = typeof data.petRoot === 'string' ? data.petRoot.trim() : '';
      const inputState = typeof data.stateFilePath === 'string' ? data.stateFilePath.trim() : '';

      const prevConfiguredRoot = configuredPetRoot;
      const prevConfiguredState = configuredStateFilePath;

      if (inputRoot) {
        const normalized = normalizePetRoot(inputRoot);
        const expectedExe = path.join(normalized, 'bin', 'OrcaPet.exe');
        if (!fs.existsSync(expectedExe)) {
          return {
            ok: false,
            error: `目标目录下未找到 bin\\OrcaPet.exe：${expectedExe}`,
          };
        }
        configuredPetRoot = normalized;
      } else {
        configuredPetRoot = '';
      }

      configuredStateFilePath = inputState ? path.resolve(inputState) : '';
      await resolvePaths(true);

      if (!resolvedPetRoot || !fs.existsSync(path.join(resolvedPetRoot, 'bin', 'OrcaPet.exe'))) {
        configuredPetRoot = prevConfiguredRoot;
        configuredStateFilePath = prevConfiguredState;
        await resolvePaths(false);
        return {
          ok: false,
          candidates: discoveredCandidates,
          error: discoveredCandidates.length > 1
            ? '检测到多个运行中的宠物实例，请在下方候选列表中点击选择目标目录。'
            : '未能定位有效的宠物目录（需包含 bin\\OrcaPet.exe），请填写正确目录后重试。',
        };
      }

      await persistHealedSettings(resolvedPetRoot, configuredStateFilePath || '');
      saveCachedPetRoot(resolvedPetRoot);
      ensureCfgStatePathAligned();
      // startupBootstrap clears the flag only when petRoot resolved; a later manual align
      // is the same "fresh setup" moment, so drop any stale user-exit flag left behind.
      clearUserRequestedStop();
      writeStateAtomic();

      return {
        ok: true,
        petRoot: resolvedPetRoot,
        stateFilePath,
        cfgPath: getCfgPath(),
        message: `已对齐到 ${resolvedPetRoot}（cfg 与 state.json 一致）`,
      };
    });

    orca.panels.handle('pet.saveSettings', async (input) => {
      const data = input && typeof input === 'object' ? input : {};
      const updates = {};
      if (typeof data.skinId === 'string' && SAFE_SKIN_ID_RE.test(data.skinId.trim())) {
        updates.Skin = data.skinId.trim();
      }
      if (typeof data.countStyle === 'string') {
        const cs = data.countStyle.trim().toUpperCase();
        if (cs === 'A' || cs === 'B' || cs === 'C') updates.CountStyle = cs;
      }
      if (typeof data.panelTheme === 'string') {
        const pt = data.panelTheme.trim().toLowerCase();
        if (pt === 'orca' || pt === 'light' || pt === 'dark') updates.PanelTheme = pt;
      }
      if (typeof data.privacyMode === 'boolean') updates.PrivacyMode = data.privacyMode ? '1' : '0';
      if (typeof data.autoDndFullscreen === 'boolean') updates.AutoDndFullscreen = data.autoDndFullscreen ? '1' : '0';
      if (typeof data.manualDnd === 'boolean') updates.ManualDnd = data.manualDnd ? '1' : '0';
      if (Number.isFinite(Number(data.stuckMinutes))) {
        updates.StuckMinutes = String(Math.max(0, Math.min(60, Math.round(Number(data.stuckMinutes)))));
      }
      if (typeof data.autoStart === 'boolean') updates.AutoStart = data.autoStart ? '1' : '0';
      if (typeof data.autoSwitch === 'boolean') updates.AutoSwitch = data.autoSwitch ? '1' : '0';
      if (typeof data.miniMode === 'boolean') updates.MiniMode = data.miniMode ? '1' : '0';
      if (Number.isFinite(Number(data.minDwellSeconds))) {
        updates.MinDwellSeconds = String(Math.max(0, Math.min(60, Math.round(Number(data.minDwellSeconds)))));
      }
      if (Number.isFinite(Number(data.fallbackPollSeconds))) {
        updates.FallbackPollSeconds = String(Math.max(15, Math.min(300, Math.round(Number(data.fallbackPollSeconds)))));
      }
      if (typeof data.showStartToast === 'boolean') updates.ShowStartToast = data.showStartToast ? 'True' : 'False';
      if (typeof data.showProgressToast === 'boolean') updates.ShowProgressToast = data.showProgressToast ? 'True' : 'False';
      if (typeof data.showFinishToast === 'boolean') updates.ShowFinishToast = data.showFinishToast ? 'True' : 'False';

      if (!getCfgPath()) {
        await resolvePaths(true);
      }
      if (!getCfgPath()) {
        return { ok: false, error: 'pet_root_unresolved' };
      }
      try {
        writeCfg(getCfgPath(), updates);
        return { ok: true };
      } catch (err) {
        const msg = err && err.message ? err.message : String(err);
        orca.log(`[pet-state-bridge] saveSettings writeCfg failed: ${msg}`);
        return { ok: false, error: msg };
      }
    });

    orca.panels.handle('pet.updateSkinMapping', async (input) => {
      const skinId = input && typeof input.skinId === 'string' ? input.skinId.trim() : '';
      const forText = input && typeof input.forText === 'string' ? input.forText.trim() : '';
      if (!SAFE_SKIN_ID_RE.test(skinId)) {
        return { ok: false, error: 'invalid_skin_id' };
      }
      const skinsDir = getSkinsDir();
      if (!skinsDir) return { ok: false, error: 'pet_root_unresolved' };
      try {
        const overrides = loadLocalSkinOverrides(skinsDir);
        const parts = forText
          .split(/[,，]/)
          .map((s) => s.trim())
          .filter(Boolean);
        if (parts.length === 0) {
          delete overrides[skinId];
        } else {
          overrides[skinId] = parts;
        }
        saveLocalSkinOverrides(skinsDir, overrides);
        cachedSkins.sig = '';
        writeCfg(getCfgPath(), { ReloadSkins: '1' });
        return { ok: true, file: getLocalOverridesPath(skinsDir) };
      } catch (err) {
        const msg = err && err.message ? err.message : String(err);
        orca.log(`[pet-state-bridge] updateSkinMapping failed: ${msg}`);
        return { ok: false, error: msg };
      }
    });

    orca.panels.handle('pet.control', async (input) => {
      const action = input && typeof input.action === 'string' ? input.action : '';
      if (action === 'start') {
        crashCircuitOpen = false;
        crashTimestamps = [];
        zeroExitCircuitOpen = false;
        zeroExitTimestamps = [];
        unexpectedExitStreak = 0;
        clearUserRequestedStop();
        return await launchPet('panel-start');
      }
      if (action === 'stop') return await stopPetByUser();
      if (action === 'restart') {
        crashCircuitOpen = false;
        crashTimestamps = [];
        zeroExitCircuitOpen = false;
        zeroExitTimestamps = [];
        unexpectedExitStreak = 0;
        await stopPetByUser();
        await new Promise((r) => setTimeout(r, 250));
        clearUserRequestedStop();
        return await launchPet('panel-restart');
      }
      if (action === 'resetPosition') {
        if (!getCfgPath()) await resolvePaths(true);
        if (!getCfgPath()) return { ok: false, error: 'pet_root_unresolved' };
        try {
          writeCfg(getCfgPath(), { ResetPosition: '1' });
          return { ok: true };
        } catch (err) {
          const msg = err && err.message ? err.message : String(err);
          orca.log(`[pet-state-bridge] resetPosition failed: ${msg}`);
          return { ok: false, error: msg };
        }
      }
      if (action === 'syncStatePath') {
        if (!resolvedPetRoot) await resolvePaths(true);
        if (!resolvedPetRoot) return { ok: false, error: 'pet_root_unresolved' };
        const aligned = ensureCfgStatePathAligned();
        writeStateAtomic();
        return { ok: true, aligned };
      }
      if (action === 'dismissFailure') {
        const dismissPath = getDismissedFailuresPath();
        if (!dismissPath) return { ok: false, error: 'pet_root_unresolved' };
        pruneExpiredFailedItems();
        const loaded = tryLoadDismissedFailures(dismissPath);
        if (!loaded.ok) {
          orca.log(`[pet-state-bridge] dismissFailure aborted: failed to read existing ${dismissPath}`);
          return { ok: false, error: 'read_failed' };
        }
        const existing = loaded.items;
        const existingSet = new Set(existing.map((d) => d.id.toLowerCase()));
        const now = Date.now();
        const dismissAll = Boolean(input && input.all);
        const targetId = input && typeof input.id === 'string' ? input.id.trim() : '';
        const toAdd = [];

        if (dismissAll) {
          for (const f of failedItems) {
            if (!f || !f.id || existingSet.has(f.id.toLowerCase())) continue;
            toAdd.push({
              id: f.id,
              workspaceName: f.workspaceName || '',
              worktreeId: f.worktreeId || '',
              errorSummary: f.errorSummary || '',
              at: f.at || 0,
              dismissedAt: now,
            });
            existingSet.add(f.id.toLowerCase());
          }
        } else if (targetId && !existingSet.has(targetId.toLowerCase())) {
          const matched = failedItems.find((f) => f && f.id && f.id.toLowerCase() === targetId.toLowerCase());
          toAdd.push({
            id: matched ? matched.id : targetId,
            workspaceName: matched ? (matched.workspaceName || '') : '',
            worktreeId: matched ? (matched.worktreeId || '') : '',
            errorSummary: matched ? (matched.errorSummary || '') : '',
            at: matched ? (matched.at || 0) : 0,
            dismissedAt: now,
          });
          existingSet.add(targetId.toLowerCase());
        }

        const nextDismissed = [...toAdd, ...existing];
        const saved = saveDismissedFailures(dismissPath, nextDismissed);
        if (!saved) return { ok: false, error: 'write_failed' };
        lastKnownDismissedFailures = nextDismissed;
        const pendingCount = failedItems.filter((f) => !existingSet.has(String(f.id || '').toLowerCase())).length;
        return { ok: true, dismissedCount: nextDismissed.length, pendingCount };
      }
      if (action === 'clearDismissedFailures') {
        const dismissPath = getDismissedFailuresPath();
        if (!dismissPath) return { ok: false, error: 'pet_root_unresolved' };
        pruneExpiredFailedItems();
        const saved = saveDismissedFailures(dismissPath, []);
        if (!saved) return { ok: false, error: 'write_failed' };
        lastKnownDismissedFailures = [];
        return { ok: true, dismissedCount: 0, pendingCount: failedItems.length };
      }
      return { ok: false, error: 'unknown_action' };
    });
  }

  if (orca.settings && typeof orca.settings.onDidChange === 'function') {
    disposables.push(
      orca.settings.onDidChange(async () => {
        if (isPersistingSettings) return;
        await loadSettings(true);
        ensureCfgStatePathAligned();
        writeStateAtomic();
      }),
    );
  }

  disposables.push(
    orca.events.on('agent.status.changed', async (ev) => {
      if (!ev) return;
      ensureTodayStats();
      const wsId = ev.workspaceListId || ev.workspaceId || '';
      if (wsId && !workspacesById.has(wsId)) {
        await refreshWorkspaces();
      }
      const wsInfo = resolveWorkspaceInfo(wsId);
      const key = ev.terminalId || ev.paneKey || ev.sessionId || ev.orcaSessionId || `${wsId || 'global'}:event`;

      let meta = agentMetaCache.get(key) || (ev.terminalId ? agentMetaCache.get(ev.terminalId) : null);
      if (!meta && wsId) {
        try {
          const res = await orca.host.call('agents.list', { workspaceId: wsId });
          const agents = res && Array.isArray(res.agents) ? res.agents : [];
          for (const ag of agents) {
            if (!ag) continue;
            const m = {
              agentType: ag.agent || 'agent',
              title: stripMarkdown((ag.task && ag.task.title) || ag.title || '', 64),
            };
            if (ag.sessionId) agentMetaCache.set(ag.sessionId, m);
            if (ag.terminalId) agentMetaCache.set(ag.terminalId, m);
          }
          meta = agentMetaCache.get(key) || (ev.terminalId ? agentMetaCache.get(ev.terminalId) : null);
        } catch {
          // non-fatal
        }
      }

      const prev = activeItems.get(key);
      const now = ev.receivedAt || Date.now();
      const resolvedTitle = stripMarkdown(ev.title || (meta && meta.title) || (prev && prev.title) || '', 64);
      const item = {
        id: key,
        workspaceName: wsInfo.name,
        botName: wsInfo.name,
        hostId: wsInfo.hostId,
        hostLabel: wsInfo.hostLabel,
        hasUnread: wsInfo.unread,
        agentType: (meta && meta.agentType) || (prev && prev.agentType) || 'agent',
        state: ev.state || 'done',
        title: resolvedTitle,
        toolName: (prev && prev.toolName) || '',
        lastAction: (prev && prev.lastAction) || '',
        recentActions: prev && Array.isArray(prev.recentActions) ? [...prev.recentActions] : [],
        worktreeId: wsId,
        startedAt: (prev && prev.startedAt) || (ev.mainAgent && ev.mainAgent.stateStartedAt) || now,
        updatedAt: now,
        lastActivityAt: now,
      };
      if (item.recentActions.length === 0 && resolvedTitle) {
        pushRecentAction(item, resolvedTitle);
      }

      if (isWorkingState(ev.state)) {
        const isNewStart = !prev;
        const dailyKey = resolveLocalDailySessionKey(ev, wsId, key);
        activeItems.set(key, item);
        if (dailyKey) activeDailyKeyByItemId.set(key, dailyKey);
        if (isNewStart) {
          reportedFailureByKey.delete(key);
          if (recordDailySessionStart(dailyStats, dailyKey)) {
            saveDailyStats(getDailyStatsPath(), dailyStats);
          }
          recordEvent('started', item, resolvedTitle);
        }
      } else if (isAttentionState(ev.state)) {
        activeItems.delete(key);
        activeDailyKeyByItemId.delete(key);
        recordEvent('permission', item, ev.state === 'waiting' ? '需要授权或确认，点此跳 Orca' : '任务受阻，点此跳 Orca 查看');
        void refreshBotItems(false).then(() => scheduleFlush(100));
      } else {
        const failed = ev.mainAgent && ev.mainAgent.outcome === 'failure';
        const dailyKey = activeDailyKeyByItemId.get(key) || resolveLocalDailySessionKey(ev, wsId, key);
        if (prev) {
          activeItems.delete(key);
          activeDailyKeyByItemId.delete(key);
          lastProgressByKey.delete(key);
          if (failed) {
            reportedFailureByKey.set(key, { at: now });
            const rec = recordFailedItem(prev, '任务执行失败，请查看');
            if (recordDailySessionFailed(dailyStats, dailyKey, prev.startedAt || now, now)) {
              saveDailyStats(getDailyStatsPath(), dailyStats);
            }
            if (!rec.dismissed && !rec.duplicate) {
              recordEvent('error', prev, '执行出错，请查看');
            }
          } else {
            if (recordDailySessionCompleted(dailyStats, dailyKey, prev.startedAt || now, now)) {
              saveDailyStats(getDailyStatsPath(), dailyStats);
            }
            recordEvent('finished', prev, prev.title || '');
          }
        } else if (failed) {
          if (!reportedFailureByKey.has(key)) {
            reportedFailureByKey.set(key, { at: now });
            const rec = recordFailedItem(item, '任务执行失败，请查看');
            if (!rec.dismissed && !rec.duplicate) {
              if (recordDailySessionFailed(dailyStats, dailyKey, null, now)) {
                saveDailyStats(getDailyStatsPath(), dailyStats);
              }
              recordEvent('error', item, '执行出错，请查看');
            }
          }
        }
        void refreshWorkspaces().then(() => refreshBotItems(false)).then(() => scheduleFlush(120));
      }

      ensureActiveProgressLoop();
      scheduleFlush(80);
    }),
  );

  if (orca.hooks && typeof orca.hooks.on === 'function') {
    disposables.push(
      orca.hooks.on('agent.tool.before', (ev) => {
        try {
          if (!ev || !ev.tool) return;
          const wsId = ev.workspaceId || '';
          const item = findActiveItemByTerminalOrWorkspace(ev.terminalId, wsId);
          const now = Date.now();
          const toolName = stripMarkdown(ev.tool, 24);
          const detail = summarizeToolInput(toolName, ev.input);

          if (item) {
            item.toolName = toolName;
            const formatted = detail ? `${toolName} · ${detail}` : toolName;
            pushRecentAction(item, formatted);
            item.updatedAt = now;
            item.lastActivityAt = now;
            if (!item.agentType || item.agentType === 'agent') {
              item.agentType = ev.agent || item.agentType;
            }

            const prevProg = lastProgressByKey.get(item.id);
            const sameTool = prevProg && prevProg.tool === toolName;
            const inCooldown = prevProg && now - prevProg.at < PROGRESS_COOLDOWN_MS;
            if (!sameTool && !inCooldown) {
              lastProgressByKey.set(item.id, { tool: toolName, at: now });
              recordEvent('progress', item, formatted);
            }
            scheduleFlush(120);
          }
        } catch {
          // never block hook
        }
      }),
    );

    disposables.push(
      orca.hooks.on('agent.tool.after', (ev) => {
        try {
          if (!ev || !ev.tool) return;
          const wsId = ev.workspaceId || '';
          const item = findActiveItemByTerminalOrWorkspace(ev.terminalId, wsId);
          if (item) {
            item.updatedAt = Date.now();
            item.lastActivityAt = Date.now();
            const out = ev.output;
            if (out && typeof out === 'object' && (out.isError || out.error)) {
              const nowMs = Date.now();
              const errSummary = stripMarkdown(`${ev.tool} 报错：${out.error || out.message || '执行失败'}`, 64);
              const toolErrKey = `${item.id}|${errSummary}`;
              const prevErrAt = recentToolErrorByKey.get(toolErrKey) || 0;
              if (nowMs - prevErrAt >= TOOL_ERROR_DEDUPE_MS) {
                recentToolErrorByKey.set(toolErrKey, nowMs);
                const rec = recordFailedItem(item, errSummary, `tool:${stripMarkdown(ev.tool, 24)}`);
                if (!rec.dismissed && !rec.duplicate) {
                  recordEvent('error', item, errSummary);
                  scheduleFlush(100);
                }
              }
            }
          }
        } catch {
          // observe only
        }
      }),
    );
  }

  disposables.push(
    orca.events.on('workspace.created', async (ev) => {
      if (ev && (ev.workspaceListId || ev.workspaceId)) {
        const id = ev.workspaceListId || ev.workspaceId;
        workspacesById.set(id, {
          id,
          name: path.basename(ev.path || '') || ev.branch || '新工作区',
          path: ev.path || '',
          kind: ev.kind || 'worktree',
          hostId: 'local',
          hostLabel: '',
          unread: false,
        });
        totalWorktrees = workspacesById.size;
      } else {
        await refreshWorkspaces();
      }
      scheduleFlush(150);
    }),
  );

  disposables.push(
    orca.events.on('workspace.removed', (ev) => {
      const id = ev && (ev.workspaceListId || ev.workspaceId);
      if (id) {
        workspacesById.delete(id);
        totalWorktrees = workspacesById.size;
        for (const [key, item] of activeItems.entries()) {
          if (item.worktreeId === id) {
            activeItems.delete(key);
            activeDailyKeyByItemId.delete(key);
            lastProgressByKey.delete(key);
            recordEvent('finished', item);
          }
        }
        ensureActiveProgressLoop();
        scheduleFlush(150);
      }
    }),
  );

  disposables.push(
    orca.events.on('workspace.changed', async () => {
      // Strictly mirror Orca's real unread state whenever focus/workspace changes
      await refreshWorkspaces();
      await refreshBotItems(false);
      scheduleFlush(100);
    }),
  );

  // Adaptive attention sync: 20s while unread/needs-you exist (prompt clear), 25s when idle
  // so newly flagged Needs-you items appear within <=30s while keeping idle CPU near 0%
  function scheduleAttentionSync() {
    if (disposed) return;
    if (attentionTimer) clearTimeout(attentionTimer);
    const hasPendingAttention = attentionState.unreadCount > 0 || attentionState.needsYou.length > 0;
    const intervalMs = hasPendingAttention ? ATTENTION_ACTIVE_POLL_MS : ATTENTION_IDLE_POLL_MS;
    attentionTimer = setTimeout(async () => {
      if (disposed) return;
      try {
        const prevKey = JSON.stringify({ attentionState, activeCount: activeItems.size });
        const workspaces = await refreshWorkspaces();
        if (Array.isArray(workspaces)) {
          const activeWsIds = new Set();
          for (const ws of workspaces) {
            if (!ws || !ws.id) continue;
            const isWorking = ws.status && (ws.status.state === 'working' || ws.status.state === 'permission');
            if (isWorking) {
              activeWsIds.add(ws.id);
              await syncWorkspaceAgents(ws);
            }
          }
          // Reconcile ONLY when workspace.list succeeded; never clear activeItems on transient failure!
          for (const [k, item] of Array.from(activeItems.entries())) {
            if (item.worktreeId && !activeWsIds.has(item.worktreeId)) {
              activeItems.delete(k);
              activeDailyKeyByItemId.delete(k);
            }
          }
        }
        await refreshBotItems(true);
        ensureActiveProgressLoop();
        const prunedFailed = pruneExpiredFailedItems();
        if (prunedFailed || JSON.stringify({ attentionState, activeCount: activeItems.size }) !== prevKey) {
          writeStateAtomic();
        }
      } finally {
        scheduleAttentionSync();
      }
    }, intervalMs);
  }

  // Run slow process discovery, auto-start, and initial CLI/workspace sync asynchronously
  // so activate() returns immediately and never trips Orca's 10s worker-ready timeout.
  async function startupBootstrap() {
    try {
      if (disposed) return;
      await refreshRuntimeState(true);
      if (disposed) return;
      if (resolvedPetRoot) {
        ensureCfgStatePathAligned();
        clearUserRequestedStop();
        unexpectedExitStreak = 0;
        if (isAutoStartEnabled()) {
          await launchPet('orca-autostart');
        }
        ensurePetWatchdog();
      } else if (!configuredPetRoot && petRootSource !== 'multiple-candidates' && isAutoStartEnabled()) {
        clearUserRequestedStop();
        unexpectedExitStreak = 0;
        await launchPet('orca-autostart');
        if (resolvedPetRoot) {
          ensureCfgStatePathAligned();
          ensurePetWatchdog();
        }
      } else {
        orca.log('[pet-state-bridge] petRoot unresolved on startup; waiting for manual align, start click, or running OrcaPet.exe.');
      }
      await initialSync();
    } catch (err) {
      orca.log(`[pet-state-bridge] startupBootstrap failed: ${err && err.message ? err.message : String(err)}`);
    } finally {
      if (!disposed) {
        scheduleAttentionSync();
        scheduleRemotePoll();
        ensurePetWatchdog();
      }
    }
  }
  void startupBootstrap();

  return {
    dispose() {
      disposed = true;
      stopActiveProgressLoop();
      if (flushTimer) {
        clearTimeout(flushTimer);
        flushTimer = null;
      }
      if (restartTimer) {
        clearTimeout(restartTimer);
        restartTimer = null;
      }
      if (petWatchdogTimer) {
        clearInterval(petWatchdogTimer);
        petWatchdogTimer = null;
      }
      if (attentionTimer) {
        clearTimeout(attentionTimer);
        attentionTimer = null;
      }
      if (remotePollTimer) {
        clearTimeout(remotePollTimer);
        remotePollTimer = null;
      }
      for (const d of disposables) {
        try {
          if (d && typeof d.dispose === 'function') d.dispose();
        } catch {
          // ignore
        }
      }
    },
  };
}

export {
  readPluginVersion,
  getDefaultRuntimeDir,
  getRuntimeDownloadUrl,
  normalizePetRoot,
  isValidPetRoot,
  isAvaloniaPetRoot,
  discoverInstallProvenancePetRoot,
  pickStaticFallbackPetRoot,
  parseCfg,
  writeCfg,
  loadDismissedFailures,
  saveDismissedFailures,
  createFreshDailyStats,
  toPublicDailyReport,
  resolveLocalDailySessionKey,
  resolveRemoteDailySessionKey,
  recordDailySessionStart,
  recordDailySessionCompleted,
  recordDailySessionFailed,
  loadDailyStats,
  saveDailyStats,
  queryBotListCli,
  queryBotItemsCli,
  shouldRefreshBotList,
  updateBotListCache,
  buildNeedsYouEntries,
};
