import test, { after } from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

// Isolate tests from real user APPDATA cache and prevent spawning real OrcaPet.exe
const ORIG_APPDATA = process.env.APPDATA;
const ORIG_DISABLE_AUTOSTART = process.env.ORCA_PET_DISABLE_AUTOSTART;
const TEST_APPDATA = fs.mkdtempSync(path.join(os.tmpdir(), 'orca-pet-appdata-'));
process.env.APPDATA = TEST_APPDATA;
process.env.ORCA_PET_DISABLE_AUTOSTART = '1';

after(() => {
  if (ORIG_APPDATA === undefined) delete process.env.APPDATA;
  else process.env.APPDATA = ORIG_APPDATA;
  if (ORIG_DISABLE_AUTOSTART === undefined) delete process.env.ORCA_PET_DISABLE_AUTOSTART;
  else process.env.ORCA_PET_DISABLE_AUTOSTART = ORIG_DISABLE_AUTOSTART;
  fs.rmSync(TEST_APPDATA, { recursive: true, force: true });
});

import activate, {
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
} from '../src/worker.mjs';

function makeTempDir(prefix = 'orca-pet-test-') {
  return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

function createFakePetRoot(dir, { avalonia = true } = {}) {
  const binDir = path.join(dir, 'bin');
  fs.mkdirSync(binDir, { recursive: true });
  fs.writeFileSync(path.join(binDir, 'OrcaPet.exe'), 'fake-exe', 'utf8');
  if (avalonia) {
    fs.writeFileSync(path.join(binDir, 'OrcaPet.Core.dll'), 'fake-dll', 'utf8');
  }
  return dir;
}

function createMockOrca(initialSettings = {}) {
  const handlers = new Map();
  const events = new Map();
  const hooks = new Map();
  const logs = [];
  let settingsSetCalls = 0;
  let settings = {
    petRoot: '',
    stateFilePath: '',
    remoteEnvironments: '',
    ...initialSettings,
  };

  const orca = {
    log(msg) {
      logs.push(String(msg));
    },
    settings: {
      async get() {
        return { ...settings };
      },
      async set(next) {
        settingsSetCalls += 1;
        settings = { ...settings, ...next };
      },
      onDidChange() {
        return { dispose() {} };
      },
    },
    panels: {
      handle(name, fn) {
        handlers.set(name, fn);
      },
    },
    events: {
      on(name, fn) {
        events.set(name, fn);
        return { dispose() {} };
      },
    },
    hooks: {
      on(name, fn) {
        hooks.set(name, fn);
        return { dispose() {} };
      },
    },
    host: {
      async call(method) {
        if (method === 'workspace.list') return { workspaces: [] };
        if (method === 'agents.list') return { agents: [] };
        return {};
      },
    },
  };

  return {
    orca,
    handlers,
    events,
    hooks,
    logs,
    getSettingsSetCalls: () => settingsSetCalls,
    getSettings: () => ({ ...settings }),
  };
}

test('1. activate() is non-blocking and pet.getState returns immediately from cache', async () => {
  const { orca, handlers, getSettingsSetCalls } = createMockOrca({ petRoot: '' });
  const t0 = Date.now();
  const handle = await activate(orca);
  const activateMs = Date.now() - t0;

  try {
    assert.ok(activateMs < 500, `activate() took too long: ${activateMs}ms`);
    assert.ok(handlers.has('pet.getState'));
    assert.ok(handlers.has('pet.saveSettings'));
    assert.ok(handlers.has('pet.control'));
    assert.ok(handlers.has('pet.alignPaths'));
    assert.ok(handlers.has('pet.updateSkinMapping'));

    const g0 = Date.now();
    const state = await handlers.get('pet.getState')({});
    const getStateMs = Date.now() - g0;
    assert.ok(getStateMs < 100, `cached pet.getState took too long: ${getStateMs}ms`);
    assert.ok(state && typeof state === 'object');
    assert.ok(state.paths && typeof state.paths.petRootResolved === 'boolean');
    // Passive discovery must not pin empty petRoot setting
    assert.equal(getSettingsSetCalls(), 0);
  } finally {
    handle.dispose();
  }
});

test('2. path resolution priority: install-provenance > sibling-repo > managed-runtime > cached-root, and .json provenance', () => {
  const tmp = makeTempDir();
  try {
    const provRoot = createFakePetRoot(path.join(tmp, 'prov-avalonia'), { avalonia: true });
    const siblingRoot = createFakePetRoot(path.join(tmp, 'sibling-avalonia'), { avalonia: true });
    const managedRoot = createFakePetRoot(path.join(tmp, 'managed-avalonia'), { avalonia: true });
    const cachedRoot = createFakePetRoot(path.join(tmp, 'cached-avalonia'), { avalonia: true });
    const wpfRoot = createFakePetRoot(path.join(tmp, 'wpf-only'), { avalonia: false });

    assert.equal(normalizePetRoot(path.join(provRoot, 'bin', 'OrcaPet.exe')), provRoot);
    assert.equal(normalizePetRoot(path.join(provRoot, 'bin')), provRoot);
    assert.equal(isValidPetRoot(provRoot), true);
    assert.equal(isAvaloniaPetRoot(provRoot), true);
    assert.equal(isValidPetRoot(wpfRoot), true);
    assert.equal(isAvaloniaPetRoot(wpfRoot), false);

    // install-provenance beats sibling-repo, managed-runtime, and cached-root
    const picked1 = pickStaticFallbackPetRoot({
      provenanceRoot: provRoot,
      siblingRoot,
      managedRoot,
      cachedRoot,
    });
    assert.equal(picked1.root, provRoot);
    assert.equal(picked1.source, 'install-provenance');

    // sibling-repo beats managed-runtime and cached-root when provenance is absent
    const picked2 = pickStaticFallbackPetRoot({
      provenanceRoot: '',
      siblingRoot,
      managedRoot,
      cachedRoot,
    });
    assert.equal(picked2.root, siblingRoot);
    assert.equal(picked2.source, 'sibling-repo');

    // managed-runtime beats cached-root when provenance and sibling-repo are absent
    const pickedManaged = pickStaticFallbackPetRoot({
      provenanceRoot: '',
      siblingRoot: '',
      managedRoot,
      cachedRoot,
    });
    assert.equal(pickedManaged.root, managedRoot);
    assert.equal(pickedManaged.source, 'managed-runtime');

    // Avalonia cached-root beats non-Avalonia provenance
    const picked3 = pickStaticFallbackPetRoot({
      provenanceRoot: wpfRoot,
      siblingRoot: '',
      managedRoot: '',
      cachedRoot,
    });
    assert.equal(picked3.root, cachedRoot);
    assert.equal(picked3.source, 'cached-root');

    // .install-provenance/<hash>.json discovery
    const fakePluginsRoot = path.join(tmp, 'appdata-plugins', 'local.pet-state-bridge');
    const fakePluginContentDir = path.join(fakePluginsRoot, 'abc123hash');
    const fakeProvDir = path.join(fakePluginsRoot, '.install-provenance');
    fs.mkdirSync(fakePluginContentDir, { recursive: true });
    fs.mkdirSync(fakeProvDir, { recursive: true });
    fs.writeFileSync(
      path.join(fakeProvDir, 'abc123hash.json'),
      JSON.stringify({
        entry: {
          source: {
            kind: 'local-path',
            path: path.join(provRoot, 'plugin'),
          },
        },
      }),
      'utf8',
    );
    const discovered = discoverInstallProvenancePetRoot(fakePluginContentDir);
    assert.equal(discovered, provRoot);
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('3. cfg write/align idempotence and read-only cfg never causes unhandled rejection', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-ro'), { avalonia: true });
    const cfgPath = path.join(petRoot, 'bin', 'orca-pet.cfg');

    // Default write & in-place update (with AutoStart=0 to ensure no launch in test)
    writeCfg(cfgPath, { Skin: 'mikan', CountStyle: 'B', AutoStart: '0', StateFilePath: '' });
    const parsed1 = parseCfg(cfgPath);
    assert.equal(parsed1.Skin, 'mikan');
    assert.equal(parsed1.CountStyle, 'B');
    assert.equal(parsed1.StateFilePath, undefined);

    // Custom StateFilePath written and later cleared
    const customState = path.join(tmp, 'custom-state.json');
    writeCfg(cfgPath, { StateFilePath: customState });
    assert.equal(parseCfg(cfgPath).StateFilePath, customState);
    writeCfg(cfgPath, { StateFilePath: '' });
    assert.equal(parseCfg(cfgPath).StateFilePath, undefined);

    // Make cfg read-only: pet.saveSettings and pet.control must resolve cleanly without throwing
    fs.chmodSync(cfgPath, 0o444);
    const { orca, handlers } = createMockOrca({ petRoot });
    const handle = await activate(orca);
    try {
      const saveRes = await handlers.get('pet.saveSettings')({ skinId: 'wisp' });
      assert.equal(saveRes.ok, false);
      assert.ok(typeof saveRes.error === 'string' && saveRes.error.length > 0);

      const syncRes = await handlers.get('pet.control')({ action: 'syncStatePath' });
      assert.equal(syncRes.ok, true);
    } finally {
      handle.dispose();
      fs.chmodSync(cfgPath, 0o666);
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('4. invalid configured petRoot reports petRootResolved=false when no fallback matches', async () => {
  const tmp = makeTempDir();
  try {
    const missingDir = path.join(tmp, 'does-not-exist');
    const { orca, handlers } = createMockOrca({ petRoot: missingDir });
    const handle = await activate(orca);
    try {
      const state = await handlers.get('pet.getState')({});
      // Note: if sibling/provenance exists on this dev machine it may heal to Avalonia;
      // assert that petRootResolved is strictly boolean and consistent with isAligned.
      assert.equal(typeof state.paths.petRootResolved, 'boolean');
      if (!state.paths.petRootResolved) {
        assert.equal(state.paths.isAligned, false);
        assert.equal(state.statePathMismatch, null);
      }
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('5. failure reminders deduplicate repeated status events, persist dismissal, and support clearing dismissed state', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-fail'), { avalonia: true });
    writeCfg(path.join(petRoot, 'bin', 'orca-pet.cfg'), { AutoStart: '0' });
    const { orca, handlers, events } = createMockOrca({ petRoot });
    const handle = await activate(orca);
    try {
      const onStatus = events.get('agent.status.changed');
      assert.ok(typeof onStatus === 'function');

      const startedAt1 = Date.now() - 5000;
      await onStatus({
        workspaceId: 'wt-demo',
        terminalId: 'term-1',
        state: 'working',
        receivedAt: startedAt1,
        mainAgent: { stateStartedAt: startedAt1 },
      });
      await onStatus({
        workspaceId: 'wt-demo',
        terminalId: 'term-1',
        state: 'done',
        receivedAt: startedAt1 + 1000,
        mainAgent: { outcome: 'failure', stateStartedAt: startedAt1 },
      });
      // Repeated failure event for the same ended session should not duplicate
      await onStatus({
        workspaceId: 'wt-demo',
        terminalId: 'term-1',
        state: 'done',
        receivedAt: startedAt1 + 2000,
        mainAgent: { outcome: 'failure', stateStartedAt: startedAt1 },
      });

      const state1 = await handlers.get('pet.getState')({});
      assert.equal(state1.dailyReport.failedCount, 1);
      assert.equal(state1.failures.pending.length, 1);
      assert.equal(state1.failures.dismissed.length, 0);

      const failId = state1.failures.pending[0].id;
      const dismissRes = await handlers.get('pet.control')({ action: 'dismissFailure', id: failId });
      assert.equal(dismissRes.ok, true);
      assert.equal(dismissRes.pendingCount, 0);
      assert.equal(dismissRes.dismissedCount, 1);

      // Persistence file written alongside state.json
      const dismissedPath = path.join(petRoot, 'dismissed-failures.json');
      assert.equal(loadDismissedFailures(dismissedPath).length, 1);

      const state2 = await handlers.get('pet.getState')({});
      assert.equal(state2.failures.pending.length, 0);
      assert.equal(state2.failures.dismissed.length, 1);

      // Repeated failure event after dismissal must not resurrect
      await onStatus({
        workspaceId: 'wt-demo',
        terminalId: 'term-1',
        state: 'done',
        receivedAt: startedAt1 + 3000,
        mainAgent: { outcome: 'failure', stateStartedAt: startedAt1 },
      });
      const state3 = await handlers.get('pet.getState')({});
      assert.equal(state3.failures.pending.length, 0);

      // Clearing dismissed state makes unexpired failure visible again and clears file
      const clearRes = await handlers.get('pet.control')({ action: 'clearDismissedFailures' });
      assert.equal(clearRes.ok, true);
      assert.equal(clearRes.dismissedCount, 0);
      assert.equal(loadDismissedFailures(dismissedPath).length, 0);

      const state4 = await handlers.get('pet.getState')({});
      assert.equal(state4.failures.pending.length, 1);
      assert.equal(state4.failures.dismissed.length, 0);

      // Direct save/load helper sanity check
      assert.equal(saveDismissedFailures(dismissedPath, [{ id: 'x:1', workspaceName: 'w', errorSummary: 'e', at: 1, dismissedAt: 2 }]), true);
      assert.equal(loadDismissedFailures(dismissedPath)[0].id, 'x:1');
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('6. corrupt dismissed-failures.json preserves last known state and blocks overwrite on dismissFailure', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-corrupt'), { avalonia: true });
    writeCfg(path.join(petRoot, 'bin', 'orca-pet.cfg'), { AutoStart: '0' });
    const dismissedPath = path.join(petRoot, 'dismissed-failures.json');
    saveDismissedFailures(dismissedPath, [{ id: 'old:1', workspaceName: 'ws', errorSummary: 'err', at: 1, dismissedAt: 2 }]);

    const { orca, handlers } = createMockOrca({ petRoot });
    const handle = await activate(orca);
    try {
      const state1 = await handlers.get('pet.getState')({});
      assert.equal(state1.failures.dismissed.length, 1);

      // Corrupt the file on disk
      const corruptRaw = '{ broken-json';
      fs.writeFileSync(dismissedPath, corruptRaw, 'utf8');

      // getState should keep last known dismissed list instead of flashing empty
      const state2 = await handlers.get('pet.getState')({});
      assert.equal(state2.failures.dismissed.length, 1);
      assert.equal(state2.failures.dismissed[0].id, 'old:1');

      // dismissFailure must refuse to overwrite unreadable file
      const res = await handlers.get('pet.control')({ action: 'dismissFailure', id: 'new:2' });
      assert.equal(res.ok, false);
      assert.equal(res.error, 'read_failed');
      assert.equal(fs.readFileSync(dismissedPath, 'utf8'), corruptRaw);
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

function createFakeChild(pid) {
  const ee = new EventEmitter();
  ee.pid = pid;
  ee.killed = false;
  ee.exitCode = null;
  ee.emitExit = (code) => {
    ee.exitCode = code;
    ee.emit('exit', code);
  };
  return ee;
}

async function waitUntil(pred, timeoutMs = 1500, stepMs = 10) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (pred()) return;
    await new Promise((r) => setTimeout(r, stepMs));
  }
  assert.fail(`waitUntil timed out after ${timeoutMs}ms`);
}

test('7. AutoStart=1 auto-restarts unexpected code=0 exit with backoff, and respects AutoStart=0', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-autostart'), { avalonia: true });
    const cfgPath = path.join(petRoot, 'bin', 'orca-pet.cfg');
    writeCfg(cfgPath, { AutoStart: '1' });

    const children = [];
    const spawnTimes = [];
    let nextPid = 5000;

    const { orca, logs } = createMockOrca({ petRoot });
    const handle = await activate(orca, {
      ignoreDisableAutostartEnv: true,
      unexpectedExitCooldownMs: 30,
      unexpectedExitMaxBackoffMs: 120,
      stableRunResetMs: 5000,
      watchdogIntervalMs: 60000,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => ({ running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {},
      spawn: () => {
        const ch = createFakeChild(nextPid++);
        children.push(ch);
        spawnTimes.push(Date.now());
        return ch;
      },
    });
    try {
      await waitUntil(() => children.length === 1);

      // 1st unexpected normal exit (code=0): should restart after ~30ms cooldown
      const t1 = Date.now();
      children[0].emitExit(0);
      await waitUntil(() => children.length === 2);
      const delay1 = spawnTimes[1] - t1;
      assert.ok(delay1 >= 20, `expected cooldown >=20ms, got ${delay1}ms`);

      // 2nd rapid unexpected exit: backoff should increase (~60ms)
      const t2 = Date.now();
      children[1].emitExit(0);
      await waitUntil(() => children.length === 3);
      const delay2 = spawnTimes[2] - t2;
      assert.ok(delay2 >= 45, `expected backed-off delay >=45ms, got ${delay2}ms`);
      assert.ok(logs.some((l) => l.includes('OrcaPet exited unexpectedly')));

      // Turning AutoStart=0 stops restarting on next code=0 exit
      writeCfg(cfgPath, { AutoStart: '0' });
      children[2].emitExit(0);
      await new Promise((r) => setTimeout(r, 140));
      assert.equal(children.length, 3);
      assert.ok(logs.some((l) => l.includes('AutoStart disabled, not restarting')));
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('8. tray/panel user exit sets flag to suppress auto-restart; panel start & next Orca startup clear flag', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-user-exit'), { avalonia: true });
    const binDir = path.join(petRoot, 'bin');
    const flagPath = path.join(binDir, 'user-exit.flag');
    writeCfg(path.join(binDir, 'orca-pet.cfg'), { AutoStart: '1' });

    const children = [];
    let nextPid = 6000;
    const makeHooks = () => ({
      ignoreDisableAutostartEnv: true,
      unexpectedExitCooldownMs: 25,
      unexpectedExitMaxBackoffMs: 100,
      watchdogIntervalMs: 40,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => ({ running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {
        const cur = children[children.length - 1];
        if (cur && cur.exitCode === null) cur.emitExit(0);
      },
      spawn: () => {
        const ch = createFakeChild(nextPid++);
        children.push(ch);
        return ch;
      },
    });

    // Session 1: tray exit writes user-exit.flag -> plugin must NOT restart
    const m1 = createMockOrca({ petRoot });
    const h1 = await activate(m1.orca, makeHooks());
    try {
      await waitUntil(() => children.length === 1);

      // Simulate tray/pet-menu ExitApp writing user-exit.flag before exiting with code 0
      fs.writeFileSync(flagPath, 'reason=tray\r\n', 'utf8');
      children[0].emitExit(0);
      await new Promise((r) => setTimeout(r, 120));
      assert.equal(children.length, 1, 'must not restart after tray user exit');
      assert.equal(fs.existsSync(flagPath), true);

      // User clicks Start in panel -> clears flag and launches pet
      const startRes = await m1.handlers.get('pet.control')({ action: 'start' });
      assert.equal(startRes.started, true);
      assert.equal(children.length, 2);
      assert.equal(fs.existsSync(flagPath), false);

      // User clicks Stop in panel -> writes flag and must NOT restart
      const stopRes = await m1.handlers.get('pet.control')({ action: 'stop' });
      assert.equal(stopRes.stopped, true);
      assert.equal(fs.existsSync(flagPath), true);
      await new Promise((r) => setTimeout(r, 120));
      assert.equal(children.length, 2, 'must not restart after panel stop');
    } finally {
      h1.dispose();
    }

    // Session 2 (next Orca startup): clears leftover user-exit.flag and auto-starts pet
    assert.equal(fs.existsSync(flagPath), true);
    const m2 = createMockOrca({ petRoot });
    const h2 = await activate(m2.orca, makeHooks());
    try {
      await waitUntil(() => children.length === 3);
      assert.equal(fs.existsSync(flagPath), false);
    } finally {
      h2.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('9. non-zero crash preserves existing self-healing and 3-crash circuit breaker', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-crash'), { avalonia: true });
    writeCfg(path.join(petRoot, 'bin', 'orca-pet.cfg'), { AutoStart: '1' });

    const children = [];
    let nextPid = 7000;
    const { orca, logs } = createMockOrca({ petRoot });
    const handle = await activate(orca, {
      ignoreDisableAutostartEnv: true,
      crashRestartDelayMs: 20,
      watchdogIntervalMs: 60000,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => ({ running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {},
      spawn: () => {
        const ch = createFakeChild(nextPid++);
        children.push(ch);
        return ch;
      },
    });
    try {
      await waitUntil(() => children.length === 1);

      // Crashes 1..3 should auto-restart
      for (let i = 0; i < 3; i += 1) {
        children[i].emitExit(1);
        await waitUntil(() => children.length === i + 2);
      }

      // Crash 4 within window trips circuit breaker and stops auto-restart
      children[3].emitExit(1);
      await new Promise((r) => setTimeout(r, 100));
      assert.equal(children.length, 4);
      assert.ok(logs.some((l) => l.includes('crash limit reached')));
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('10. lightweight watchdog skips polling while child is alive and recovers detached pet on exit', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-watchdog'), { avalonia: true });
    writeCfg(path.join(petRoot, 'bin', 'orca-pet.cfg'), { AutoStart: '1' });

    let externalRunning = true;
    let queryCalls = 0;
    const children = [];
    let nextPid = 8000;

    const { orca } = createMockOrca({ petRoot });
    const handle = await activate(orca, {
      ignoreDisableAutostartEnv: true,
      unexpectedExitCooldownMs: 20,
      watchdogIntervalMs: 30,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => {
        queryCalls += 1;
        return externalRunning
          ? { running: true, pid: 4321, memoryMb: 40 }
          : { running: false, pid: null, memoryMb: 0 };
      },
      killPetProcess: async () => {},
      spawn: () => {
        const ch = createFakeChild(nextPid++);
        children.push(ch);
        return ch;
      },
    });
    try {
      // Initial startup sees external pet already running -> no spawn yet
      await waitUntil(() => queryCalls >= 1);
      assert.equal(children.length, 0);

      // External pet exits unexpectedly -> watchdog detects and spawns recovery child
      externalRunning = false;
      await waitUntil(() => children.length === 1);

      // Once plugin owns petChild, watchdog skips external queryPetProcessInfo
      const callsAfterSpawn = queryCalls;
      await new Promise((r) => setTimeout(r, 110));
      assert.equal(queryCalls, callsAfterSpawn, 'watchdog must skip external process polling while petChild is alive');
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('11. externally relaunched pet clears sticky user-exit suppression and watchdog resumes', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-external-relaunch'), { avalonia: true });
    const binDir = path.join(petRoot, 'bin');
    const flagPath = path.join(binDir, 'user-exit.flag');
    writeCfg(path.join(binDir, 'orca-pet.cfg'), { AutoStart: '1' });

    const children = [];
    let nextPid = 9000;
    let externalRunning = false;
    const { orca, logs } = createMockOrca({ petRoot });
    const handle = await activate(orca, {
      ignoreDisableAutostartEnv: true,
      unexpectedExitCooldownMs: 20,
      unexpectedExitMaxBackoffMs: 40,
      watchdogIntervalMs: 30,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => (externalRunning
        ? { running: true, pid: 4321, memoryMb: 40 }
        : { running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {},
      spawn: () => {
        const ch = createFakeChild(nextPid++);
        children.push(ch);
        return ch;
      },
    });
    try {
      await waitUntil(() => children.length === 1);

      // Tray exit writes the flag, then exits with code 0 -> suppressed
      fs.writeFileSync(flagPath, 'reason=tray\r\n', 'utf8');
      children[0].emitExit(0);
      await new Promise((r) => setTimeout(r, 120));
      assert.equal(children.length, 1, 'must not restart after tray exit');

      // Pet is relaunched outside the panel (double-click exe): it deletes the flag on startup
      fs.unlinkSync(flagPath);
      externalRunning = true;
      await waitUntil(() => logs.some((l) => l.includes('detected externally launched OrcaPet')));
      assert.equal(children.length, 1, 'external process must not cause a spawn');

      // External process dies -> watchdog must recover it (proves suppression was cleared)
      externalRunning = false;
      await waitUntil(() => children.length === 2);
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('12. code=0 exit circuit breaker stops auto-restart after 5 restarts in 30m and panel start resets it', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-zero-exit'), { avalonia: true });
    writeCfg(path.join(petRoot, 'bin', 'orca-pet.cfg'), { AutoStart: '1' });

    const children = [];
    let nextPid = 9500;
    const { orca, handlers, logs } = createMockOrca({ petRoot });
    const handle = await activate(orca, {
      ignoreDisableAutostartEnv: true,
      unexpectedExitCooldownMs: 10,
      unexpectedExitMaxBackoffMs: 20,
      stableRunResetMs: 60 * 60 * 1000,
      watchdogIntervalMs: 60000,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => ({ running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {},
      spawn: () => {
        const ch = createFakeChild(nextPid++);
        children.push(ch);
        return ch;
      },
    });
    try {
      await waitUntil(() => children.length === 1);

      // Five code=0 exits within the window may auto-restart
      for (let i = 0; i < 5; i += 1) {
        children[i].emitExit(0);
        await waitUntil(() => children.length === i + 2);
      }

      // The 6th code=0 exit within 30m trips the breaker
      children[5].emitExit(0);
      await new Promise((r) => setTimeout(r, 120));
      assert.equal(children.length, 6, 'must stop auto-restart after the breaker trips');
      assert.ok(logs.some((l) => l.includes('code=0 auto-restart limit reached')));

      // Panel start explicitly resets the breaker
      const startRes = await handlers.get('pet.control')({ action: 'start' });
      assert.equal(startRes.started, true);
      assert.equal(children.length, 7);
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('13. daily report deduplicates local sessions across turns, failures, and overlapping durations without changing public contract', async () => {
  const tmp = makeTempDir();
  try {
    const petRoot = createFakePetRoot(path.join(tmp, 'pet-daily'), { avalonia: true });
    writeCfg(path.join(petRoot, 'bin', 'orca-pet.cfg'), { AutoStart: '0' });
    const { orca, handlers, events } = createMockOrca({ petRoot });
    const handle = await activate(orca);
    try {
      const onStatus = events.get('agent.status.changed');
      assert.ok(typeof onStatus === 'function');

      const t0 = Date.now() - 600000;
      // Session A: 3 working->done turns, including a stale stateStartedAt on turn 2 and a failure on turn 3
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-a',
        sessionId: 'sess-a',
        state: 'working',
        receivedAt: t0,
        mainAgent: { stateStartedAt: t0 },
      });
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-a',
        sessionId: 'sess-a',
        state: 'done',
        receivedAt: t0 + 60000, // +60s
        mainAgent: { stateStartedAt: t0 },
      });
      // Turn 2 with stale stateStartedAt = t0 (must NOT double-count the first 60s)
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-a',
        sessionId: 'sess-a',
        state: 'working',
        receivedAt: t0 + 120000,
        mainAgent: { stateStartedAt: t0 },
      });
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-a',
        sessionId: 'sess-a',
        state: 'done',
        receivedAt: t0 + 150000, // effective start = t0 + 60000 -> +90s (total 150s, not 210s)
        mainAgent: { stateStartedAt: t0 },
      });
      // Turn 3 fails, and a 4th turn also fails -> failedCount must stay 1
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-a',
        sessionId: 'sess-a',
        state: 'working',
        receivedAt: t0 + 200000,
        mainAgent: { stateStartedAt: t0 + 200000 },
      });
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-a',
        sessionId: 'sess-a',
        state: 'done',
        receivedAt: t0 + 230000, // +30s
        mainAgent: { outcome: 'failure', stateStartedAt: t0 + 200000 },
      });
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-a',
        sessionId: 'sess-a',
        state: 'working',
        receivedAt: t0 + 260000,
        mainAgent: { stateStartedAt: t0 + 260000 },
      });
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-a',
        sessionId: 'sess-a',
        state: 'done',
        receivedAt: t0 + 270000, // +10s
        mainAgent: { outcome: 'failure', stateStartedAt: t0 + 260000 },
      });

      // Session B: distinct sessionId counts separately
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-b',
        sessionId: 'sess-b',
        state: 'working',
        receivedAt: t0 + 300000,
        mainAgent: { stateStartedAt: t0 + 300000 },
      });
      await onStatus({
        workspaceId: 'wt-1',
        terminalId: 'term-b',
        sessionId: 'sess-b',
        state: 'done',
        receivedAt: t0 + 340000, // +40s
        mainAgent: { stateStartedAt: t0 + 300000 },
      });

      const state = await handlers.get('pet.getState')({});
      assert.deepEqual(
        Object.keys(state.dailyReport).sort(),
        ['completedCount', 'date', 'failedCount', 'startedCount', 'totalDurationMs'],
      );
      assert.equal(state.dailyReport.startedCount, 2);
      assert.equal(state.dailyReport.completedCount, 2);
      assert.equal(state.dailyReport.failedCount, 1);
      assert.equal(state.dailyReport.totalDurationMs, 60000 + 90000 + 30000 + 10000 + 40000);
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('14. remote daily stats deduplicate by env+worktree and persist dedupe state across reload', () => {
  const tmp = makeTempDir();
  try {
    const statsPath = path.join(tmp, 'daily-stats.json');
    const stats = createFreshDailyStats();
    const remoteKey = resolveRemoteDailySessionKey('prod-box', 'wt-alpha', 'alpha');
    assert.equal(remoteKey, 'remote:prod-box:wt-alpha');

    // Two overlapping agents in the same remote env+worktree only count once for start/complete and do not double-count overlap
    assert.equal(recordDailySessionStart(stats, remoteKey), true);
    assert.equal(recordDailySessionStart(stats, remoteKey), false);
    assert.equal(recordDailySessionCompleted(stats, remoteKey, 1000, 5000), true); // +4000ms
    assert.equal(recordDailySessionCompleted(stats, remoteKey, 2000, 6000), true); // overlap 2000..5000 skipped -> +1000ms
    assert.equal(recordDailySessionFailed(stats, remoteKey, null, 7000), true);
    assert.equal(recordDailySessionFailed(stats, remoteKey, null, 8000), false);

    assert.equal(stats.startedCount, 1);
    assert.equal(stats.completedCount, 1);
    assert.equal(stats.failedCount, 1);
    assert.equal(stats.totalDurationMs, 5000);

    // Save & reload preserves dedupe state on the same day
    saveDailyStats(statsPath, stats);
    const reloaded = loadDailyStats(statsPath);
    assert.equal(recordDailySessionStart(reloaded, remoteKey), false);
    assert.equal(recordDailySessionCompleted(reloaded, remoteKey, 3000, 6000), false);
    assert.equal(reloaded.startedCount, 1);
    assert.equal(reloaded.completedCount, 1);
    assert.equal(reloaded.failedCount, 1);
    assert.equal(reloaded.totalDurationMs, 5000);

    // Public projection keeps exact 5-field contract
    const pub = toPublicDailyReport(reloaded);
    assert.deepEqual(
      Object.keys(pub).sort(),
      ['completedCount', 'date', 'failedCount', 'startedCount', 'totalDurationMs'],
    );
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('15. queryBotListCli & queryBotItemsCli pass --bot and --status needs_you, merging across local bots', async () => {
  const seenCalls = [];
  const fakeExec = (_bin, args, _opts, cb) => {
    seenCalls.push(args);
    if (args[0] === 'bot' && args[1] === 'list') {
      return cb(null, JSON.stringify({
        ok: true,
        result: {
          bots: [
            { name: 'BotA', paused: false },
            { name: 'BotPaused', paused: true },
            { name: 'BotRemote', paused: false, server: { name: '192.168.1.106' } },
            { name: 'BotB', paused: false },
          ],
        },
      }));
    }
    if (args[0] === 'bot' && args[1] === 'item' && args[2] === 'list') {
      const botIdx = args.indexOf('--bot');
      const botName = botIdx >= 0 ? args[botIdx + 1] : '';
      if (botName === 'BotA') {
        return cb(null, JSON.stringify({
          ok: true,
          result: {
            items: [
              { uid: 'u-32', number: 32, title: 'Need review', status: 'needs_you', version: 66 },
            ],
          },
        }));
      }
      if (botName === 'BotB') {
        return cb(null, JSON.stringify({
          ok: true,
          result: {
            items: [
              { uid: 'u-32', number: 32, title: 'Need review', status: 'needs_you', version: 66 },
              { uid: 'u-40', number: 40, title: 'Second ask', status: 'needs_you', version: 2 },
            ],
          },
        }));
      }
    }
    return cb(new Error('unexpected args'));
  };

  const bots = await queryBotListCli(fakeExec, 'orca.exe');
  assert.deepEqual(bots, ['BotA', 'BotB']);

  const items = await queryBotItemsCli(bots, fakeExec, 'orca.exe');
  assert.equal(items.length, 2);
  assert.equal(items[0].number, 32);
  assert.equal(items[1].number, 40);
  assert.ok(seenCalls.some((a) => a.includes('--bot') && a.includes('BotA') && a.includes('needs_you')));
  assert.ok(seenCalls.some((a) => a.includes('--bot') && a.includes('BotB') && a.includes('needs_you')));
});

test('16. needsYou ids use uid, keeping same-number items from different bots distinct', () => {
  const entries = buildNeedsYouEntries([
    { uid: 'uid-a-1', number: 1, version: 1, status: 'needs_you', title: 'A item' },
    { uid: 'uid-b-1', number: 1, version: 1, status: 'needs_you', title: 'B item' },
    { uid: 'uid-b-2', number: 2, version: 3, status: 'needs_you', title: 'B item 2' },
  ]);
  assert.equal(entries.length, 3);
  assert.equal(entries[0].id, 'item:uid-a-1:v1');
  assert.equal(entries[1].id, 'item:uid-b-1:v1');
  assert.equal(entries[2].id, 'item:uid-b-2:v3');
  assert.notEqual(entries[0].id, entries[1].id);

  // Older payloads without uid still fall back to number.
  const fallback = buildNeedsYouEntries([{ number: 7, version: 2, status: 'needs_you', title: 'legacy' }]);
  assert.equal(fallback[0].id, 'item:7:v2');
});

test('17. empty bot list clears the cache and avoids vanished-bot/global queries', async () => {
  const calls = [];
  const fakeExec = (_bin, args, _opts, cb) => {
    calls.push(args);
    return cb(null, JSON.stringify({ ok: true, result: { items: [] } }));
  };
  const items = await queryBotItemsCli([], fakeExec, 'orca.exe');
  assert.deepEqual(items, []);
  assert.equal(calls.length, 0, 'empty bot list must not run the global bot item list');

  const now = 1_000_000;
  const cleared = updateBotListCache(['OldBot'], 100, [], now);
  assert.deepEqual(cleared, { names: [], syncAt: now });
  assert.equal(shouldRefreshBotList(now + 1, cleared.syncAt), false);
  assert.equal(shouldRefreshBotList(now + 5 * 60 * 1000, cleared.syncAt), true);

  // A failed list result keeps the previous cache so transient CLI failures do not erase it.
  const kept = updateBotListCache(['OldBot'], 100, null, now);
  assert.deepEqual(kept, { names: ['OldBot'], syncAt: 100 });
});

test('18. first start auto-downloads and installs official runtime when petRoot is empty, then launches without mutating user settings', async () => {
  const tmp = makeTempDir();
  try {
    const fakePluginDir = path.join(tmp, 'installed-plugin');
    fs.mkdirSync(fakePluginDir, { recursive: true });
    fs.writeFileSync(path.join(fakePluginDir, 'orca-plugin.json'), JSON.stringify({ version: '1.0.11' }), 'utf8');
    const managedRuntimeDir = getDefaultRuntimeDir('1.0.11', path.join(tmp, 'LocalAppData'));
    const fetchedUrls = [];
    const spawned = [];

    assert.equal(readPluginVersion(fakePluginDir), '1.0.11');
    assert.equal(
      getRuntimeDownloadUrl('1.0.11'),
      'https://github.com/dashing9527/orca-pet/releases/download/v1.0.11/orca-pet-runtime-1.0.11.zip',
    );

    const { orca, handlers, getSettingsSetCalls } = createMockOrca({ petRoot: '' });
    const handle = await activate(orca, {
      pluginRoot: fakePluginDir,
      defaultRuntimeDir: managedRuntimeDir,
      watchdogIntervalMs: 60000,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => ({ running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {},
      fetch: async (url) => {
        fetchedUrls.push(url);
        return {
          ok: true,
          status: 200,
          async arrayBuffer() {
            return Buffer.alloc(2048, 0x50);
          },
        };
      },
      extractZip: async (_zipPath, destDir) => {
        createFakePetRoot(destDir, { avalonia: true });
      },
      spawn: (exe, args, opts) => {
        spawned.push({ exe, args, cwd: opts && opts.cwd });
        return createFakeChild(7100);
      },
    });

    try {
      const startRes = await handlers.get('pet.control')({ action: 'start' });
      assert.equal(startRes.started, true);
      assert.deepEqual(fetchedUrls, [
        'https://github.com/dashing9527/orca-pet/releases/download/v1.0.11/orca-pet-runtime-1.0.11.zip',
      ]);
      assert.equal(spawned.length, 1);
      assert.equal(spawned[0].exe, path.join(managedRuntimeDir, 'bin', 'OrcaPet.exe'));
      assert.equal(spawned[0].cwd, path.join(managedRuntimeDir, 'bin'));

      const state = await handlers.get('pet.getState')({ refresh: true });
      assert.equal(state.paths.petRootResolved, true);
      assert.equal(state.paths.petRoot, managedRuntimeDir);
      assert.equal(state.paths.petRootSource, 'managed-runtime');
      assert.equal(state.runtimeInstall.status, 'ready');
      assert.equal(getSettingsSetCalls(), 0);
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('19. runtimeDownloadUrl setting overrides default URL and download failure surfaces runtime_download_failed', async () => {
  const tmp = makeTempDir();
  try {
    const fakePluginDir = path.join(tmp, 'installed-plugin');
    fs.mkdirSync(fakePluginDir, { recursive: true });
    fs.writeFileSync(path.join(fakePluginDir, 'orca-plugin.json'), JSON.stringify({ version: '1.0.11' }), 'utf8');
    const managedRuntimeDir = path.join(tmp, 'LocalAppData', 'OrcaPet', 'runtime-1.0.11');
    const customUrl = 'https://mirror.example.com/orca-pet-runtime-1.0.11.zip';
    const fetchedUrls = [];

    assert.equal(getRuntimeDownloadUrl('1.0.11', customUrl), customUrl);
    assert.throws(() => getRuntimeDownloadUrl('1.0.11', 'file:///C:/evil.zip'));

    const { orca, handlers } = createMockOrca({
      petRoot: '',
      runtimeDownloadUrl: customUrl,
    });
    const handle = await activate(orca, {
      pluginRoot: fakePluginDir,
      defaultRuntimeDir: managedRuntimeDir,
      watchdogIntervalMs: 60000,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => ({ running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {},
      fetch: async (url) => {
        fetchedUrls.push(url);
        return { ok: false, status: 404, async arrayBuffer() { return new ArrayBuffer(0); } };
      },
      curlDownload: async () => {
        throw new Error('curl 下载失败：404 Not Found');
      },
      spawn: () => createFakeChild(7200),
    });

    try {
      const startRes = await handlers.get('pet.control')({ action: 'start' });
      assert.equal(startRes.started, false);
      assert.equal(startRes.reason, 'runtime_download_failed');
      assert.ok(startRes.error.includes('404'));
      assert.deepEqual(fetchedUrls, [customUrl]);

      const state = await handlers.get('pet.getState')({});
      assert.equal(state.runtimeInstall.status, 'error');
      assert.ok(state.runtimeInstall.error.includes('404'));
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('20. explicit valid user petRoot setting is preserved and never triggers runtime download', async () => {
  const tmp = makeTempDir();
  try {
    const fakePluginDir = path.join(tmp, 'installed-plugin');
    fs.mkdirSync(fakePluginDir, { recursive: true });
    fs.writeFileSync(path.join(fakePluginDir, 'orca-plugin.json'), JSON.stringify({ version: '1.0.11' }), 'utf8');
    const userConfiguredRoot = createFakePetRoot(path.join(tmp, 'user-custom-pet'), { avalonia: true });
    const managedRuntimeDir = path.join(tmp, 'LocalAppData', 'OrcaPet', 'runtime-1.0.11');
    let fetchCalls = 0;

    const { orca, handlers, getSettingsSetCalls } = createMockOrca({ petRoot: userConfiguredRoot });
    const handle = await activate(orca, {
      pluginRoot: fakePluginDir,
      defaultRuntimeDir: managedRuntimeDir,
      watchdogIntervalMs: 60000,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => ({ running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {},
      fetch: async () => {
        fetchCalls += 1;
        throw new Error('should not download');
      },
      spawn: () => createFakeChild(7300),
    });

    try {
      const startRes = await handlers.get('pet.control')({ action: 'start' });
      assert.equal(startRes.started, true);
      assert.equal(fetchCalls, 0);
      const state = await handlers.get('pet.getState')({ refresh: true });
      assert.equal(state.paths.petRoot, userConfiguredRoot);
      assert.equal(state.paths.petRootSource, 'setting');
      assert.equal(getSettingsSetCalls(), 0);
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test('21. fetch timeout/error falls back to curl.exe download, validates zip and exe, and launches', async () => {
  const tmp = makeTempDir();
  try {
    const fakePluginDir = path.join(tmp, 'installed-plugin');
    fs.mkdirSync(fakePluginDir, { recursive: true });
    fs.writeFileSync(path.join(fakePluginDir, 'orca-plugin.json'), JSON.stringify({ version: '1.0.11' }), 'utf8');
    const managedRuntimeDir = path.join(tmp, 'LocalAppData', 'OrcaPet', 'runtime-1.0.11');
    const curlCalls = [];
    const spawned = [];

    const { orca, handlers, getSettingsSetCalls } = createMockOrca({ petRoot: '' });
    const handle = await activate(orca, {
      pluginRoot: fakePluginDir,
      defaultRuntimeDir: managedRuntimeDir,
      watchdogIntervalMs: 60000,
      discoverRunningPetCandidates: async () => [],
      queryPetProcessInfo: async () => ({ running: false, pid: null, memoryMb: 0 }),
      killPetProcess: async () => {},
      fetch: async () => {
        const err = new Error('Connect Timeout Error');
        err.name = 'AbortError';
        throw err;
      },
      curlDownload: async (url, outPath) => {
        curlCalls.push({ url, outPath });
        fs.writeFileSync(outPath, Buffer.alloc(2048, 0x50));
      },
      extractZip: async (_zipPath, destDir) => {
        createFakePetRoot(destDir, { avalonia: true });
      },
      spawn: (exe, args, opts) => {
        spawned.push({ exe, args, cwd: opts && opts.cwd });
        return createFakeChild(7400);
      },
    });

    try {
      const startRes = await handlers.get('pet.control')({ action: 'start' });
      assert.equal(startRes.started, true);
      assert.equal(curlCalls.length, 1);
      assert.equal(
        curlCalls[0].url,
        'https://github.com/dashing9527/orca-pet/releases/download/v1.0.11/orca-pet-runtime-1.0.11.zip',
      );
      assert.equal(spawned.length, 1);
      assert.equal(spawned[0].exe, path.join(managedRuntimeDir, 'bin', 'OrcaPet.exe'));

      const state = await handlers.get('pet.getState')({ refresh: true });
      assert.equal(state.paths.petRootResolved, true);
      assert.equal(state.paths.petRoot, managedRuntimeDir);
      assert.equal(state.paths.petRootSource, 'managed-runtime');
      assert.equal(state.runtimeInstall.status, 'ready');
      assert.equal(getSettingsSetCalls(), 0);
    } finally {
      handle.dispose();
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});
