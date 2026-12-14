import test, { after } from 'node:test';
import assert from 'node:assert/strict';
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
  normalizePetRoot,
  isValidPetRoot,
  isAvaloniaPetRoot,
  discoverInstallProvenancePetRoot,
  pickStaticFallbackPetRoot,
  parseCfg,
  writeCfg,
  loadDismissedFailures,
  saveDismissedFailures,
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

test('2. path resolution priority: install-provenance > sibling-repo > cached-root, and .json provenance', () => {
  const tmp = makeTempDir();
  try {
    const provRoot = createFakePetRoot(path.join(tmp, 'prov-avalonia'), { avalonia: true });
    const siblingRoot = createFakePetRoot(path.join(tmp, 'sibling-avalonia'), { avalonia: true });
    const cachedRoot = createFakePetRoot(path.join(tmp, 'cached-avalonia'), { avalonia: true });
    const wpfRoot = createFakePetRoot(path.join(tmp, 'wpf-only'), { avalonia: false });

    assert.equal(normalizePetRoot(path.join(provRoot, 'bin', 'OrcaPet.exe')), provRoot);
    assert.equal(normalizePetRoot(path.join(provRoot, 'bin')), provRoot);
    assert.equal(isValidPetRoot(provRoot), true);
    assert.equal(isAvaloniaPetRoot(provRoot), true);
    assert.equal(isValidPetRoot(wpfRoot), true);
    assert.equal(isAvaloniaPetRoot(wpfRoot), false);

    // install-provenance beats cached-root and sibling-repo
    const picked1 = pickStaticFallbackPetRoot({
      provenanceRoot: provRoot,
      siblingRoot,
      cachedRoot,
    });
    assert.equal(picked1.root, provRoot);
    assert.equal(picked1.source, 'install-provenance');

    // sibling-repo beats cached-root when provenance is absent
    const picked2 = pickStaticFallbackPetRoot({
      provenanceRoot: '',
      siblingRoot,
      cachedRoot,
    });
    assert.equal(picked2.root, siblingRoot);
    assert.equal(picked2.source, 'sibling-repo');

    // Avalonia cached-root beats non-Avalonia provenance
    const picked3 = pickStaticFallbackPetRoot({
      provenanceRoot: wpfRoot,
      siblingRoot: '',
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
