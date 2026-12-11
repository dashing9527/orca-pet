(function () {
  'use strict';

  const SVG_NS = 'http://www.w3.org/2000/svg';
  const SAFE_PNG_DATA_URL = /^data:image\/png;base64,[A-Za-z0-9+/=]+$/;

  function el(tag, attrs, text) {
    const node = document.createElement(tag);
    if (attrs) {
      for (const [k, v] of Object.entries(attrs)) {
        if (v !== undefined && v !== null) node.setAttribute(k, String(v));
      }
    }
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function svgEl(tag, attrs) {
    const node = document.createElementNS(SVG_NS, tag);
    if (attrs) {
      for (const [k, v] of Object.entries(attrs)) {
        node.setAttribute(k, String(v));
      }
    }
    return node;
  }

  function createBuiltinThumbSvg(kind) {
    const svg = svgEl('svg', { viewBox: '0 0 64 64', width: '44', height: '44' });
    svg.appendChild(svgEl('ellipse', { cx: '32', cy: '54', rx: '18', ry: '4', fill: '#94a3b8', opacity: '0.45' }));

    if (kind === 'cat') {
      svg.appendChild(svgEl('path', { d: 'M17 25 L16 12 L27 19Z', fill: '#f59e0b' }));
      svg.appendChild(svgEl('path', { d: 'M37 19 L48 12 L47 25Z', fill: '#f59e0b' }));
      svg.appendChild(svgEl('ellipse', { cx: '32', cy: '35', rx: '18', ry: '16', fill: '#f59e0b' }));
      svg.appendChild(svgEl('ellipse', { cx: '32', cy: '40', rx: '11', ry: '8', fill: '#fffbeb' }));
      svg.appendChild(svgEl('path', { d: 'M17 39 Q32 45 47 39 L45 43 Q32 49 19 43Z', fill: '#0f766e' }));
      svg.appendChild(svgEl('circle', { cx: '32', cy: '42', r: '2.2', fill: '#fbbf24' }));
      svg.appendChild(svgEl('circle', { cx: '25', cy: '31', r: '2.3', fill: '#1e293b' }));
      svg.appendChild(svgEl('circle', { cx: '39', cy: '31', r: '2.3', fill: '#1e293b' }));
    } else if (kind === 'wisp') {
      svg.appendChild(svgEl('path', { d: 'M25 18 L27 11 L32 14 L37 11 L39 18Z', fill: '#1e293b' }));
      svg.appendChild(svgEl('circle', { cx: '32', cy: '14', r: '2.4', fill: '#2dd4bf' }));
      svg.appendChild(svgEl('path', { d: 'M16 35 C16 22 22 17 32 17 C42 17 48 22 48 35 L48 47 Q40 51 32 48 Q24 51 16 47Z', fill: '#e2e8f0', stroke: '#64748b', 'stroke-width': '1.2' }));
      svg.appendChild(svgEl('rect', { x: '20', y: '26', width: '24', height: '14', rx: '7', fill: '#0f172a' }));
      svg.appendChild(svgEl('circle', { cx: '27', cy: '33', r: '2.3', fill: '#2dd4bf' }));
      svg.appendChild(svgEl('circle', { cx: '37', cy: '33', r: '2.3', fill: '#2dd4bf' }));
    } else {
      svg.appendChild(svgEl('path', { d: 'M12 36 C12 22 23 16 34 17 C45 18 52 25 51 37 C50 47 42 50 31 50 C19 50 12 45 12 36Z', fill: '#182232' }));
      svg.appendChild(svgEl('path', { d: 'M18 19 C20 12 30 11 33 17Z', fill: '#dc3848' }));
      svg.appendChild(svgEl('path', { d: 'M17 19 Q25 16 34 18', stroke: '#fbbf24', 'stroke-width': '2', fill: 'none' }));
      svg.appendChild(svgEl('ellipse', { cx: '34', cy: '27', rx: '5', ry: '3', fill: '#f8fafc' }));
      svg.appendChild(svgEl('path', { d: 'M16 42 C21 38 33 38 42 42 C41 48 22 49 16 42Z', fill: '#f8fafc' }));
      svg.appendChild(svgEl('circle', { cx: '22', cy: '33', r: '2.3', fill: '#2dd4bf' }));
      svg.appendChild(svgEl('circle', { cx: '30', cy: '33', r: '2.3', fill: '#2dd4bf' }));
    }
    return svg;
  }

  const $ = (id) => document.getElementById(id);
  const AUTO_REFRESH_MS = 4000;
  let toastTimer = null;
  let autoRefreshTimer = null;
  let isLoadingState = false;
  let dailyReportText = '';
  let lastProcSig = '';
  let lastSkinsSig = '';
  let lastPetRoot = '';

  function setInputIfNotFocused(id, value) {
    const inp = $(id);
    if (!inp) return;
    if (document.activeElement === inp) return;
    inp.value = value;
  }

  function flashStatusLine() {
    const line = $('procDot') && $('procDot').parentElement;
    if (!line) return;
    line.classList.remove('flash');
    void line.offsetWidth;
    line.classList.add('flash');
    setTimeout(() => line.classList.remove('flash'), 900);
  }

  function showNotice(msg) {
    const bar = $('toastBar');
    bar.textContent = String(msg || '');
    bar.style.display = 'block';
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { bar.style.display = 'none'; }, 2400);
  }

  async function rpc(name, input) {
    if (window.orca && window.orca.plugin && typeof window.orca.plugin.request === 'function') {
      const res = await window.orca.plugin.request(name, input || {});
      return res && res.output !== undefined ? res.output : res;
    }
    throw new Error('Orca plugin bridge unavailable');
  }

  async function saveCfg(patch, msg) {
    const res = await rpc('pet.saveSettings', patch);
    if (res && res.ok === false) {
      showNotice('未定位到宠物目录，请先在「路径与同步」填写目录并点一键对齐');
      return false;
    }
    if (msg) showNotice(msg);
    return true;
  }

  function applyPanelTheme(mode) {
    if (mode === 'light' || mode === 'dark') {
      document.documentElement.setAttribute('data-panel-theme', mode);
    } else {
      document.documentElement.removeAttribute('data-panel-theme');
    }
  }

  function clearChildren(node) {
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function render(state) {
    const proc = state.process || {};
    const dot = $('procDot');
    if (proc.running) {
      dot.className = 'dot on';
      $('procText').textContent = `运行中 · PID ${proc.pid} · 工作集 ${Number(proc.memoryMb || 0).toFixed(1)} MB`;
    } else {
      dot.className = state.crashCircuitOpen ? 'dot warn' : 'dot';
      const reason = proc.reason ? `（${proc.reason}）` : '';
      $('procText').textContent = state.crashCircuitOpen
        ? '已熔断停止（10分钟内异常超3次）'
        : `未运行${reason}`;
    }

    const paths = state.paths || {};
    const curPetRoot = String(paths.petRoot || '');
    const curProcSig = `${Boolean(proc.running)}|${proc.pid || ''}|${curPetRoot}|${Boolean(state.crashCircuitOpen)}`;
    if (lastProcSig && curProcSig !== lastProcSig) {
      flashStatusLine();
    }
    lastProcSig = curProcSig;

    const crashBox = $('crashBox');
    clearChildren(crashBox);
    if (state.statePathMismatch) {
      crashBox.style.display = 'block';
      crashBox.appendChild(el('div', null, '状态文件路径不一致：插件与宠物 cfg 指向不同文件，可能导致不同步。'));
      const syncBtn = el('button', { style: 'margin-top:5px;' }, '一键对齐到插件路径');
      syncBtn.addEventListener('click', async () => {
        await rpc('pet.control', { action: 'syncStatePath' });
        showNotice('已对齐 StateFilePath，请重启宠物生效');
        await loadState();
      });
      crashBox.appendChild(syncBtn);
    } else if (state.latestCrash) {
      crashBox.style.display = 'block';
      crashBox.textContent = `最近崩溃日志：${state.latestCrash}`;
    } else {
      crashBox.style.display = 'none';
    }

    setInputIfNotFocused('inpPetRoot', paths.petRoot || '');
    setInputIfNotFocused('inpStatePath', paths.stateFilePath || '');
    const pathHint = $('pathStatusHint');
    if (paths.petRoot) {
      const srcLabel = paths.petRootSource === 'setting'
        ? '手动配置'
        : (paths.petRootSource === 'running-process-avalonia'
          ? '自动发现（优先 Avalonia）'
          : (paths.petRootSource === 'running-process' ? '自动发现运行中进程' : '同级目录'));
      pathHint.textContent = paths.isAligned
        ? `已对齐（来源：${srcLabel}）`
        : `待对齐（来源：${srcLabel}，点击右上角「一键对齐」写入同一路径）`;
    } else if (paths.petRootSource === 'multiple-candidates') {
      pathHint.textContent = '检测到多个运行中的宠物实例，请点击下方候选目录进行对齐：';
    } else {
      pathHint.textContent = '未定位宠物目录：请填写包含 bin\\OrcaPet.exe 的目录，或先启动宠物后点「一键对齐」。';
    }

    const candBox = $('pathCandidates');
    clearChildren(candBox);
    const candidates = Array.isArray(paths.candidates) ? paths.candidates : [];
    if (candidates.length > 1) {
      for (const c of candidates) {
        const tag = c.isAvalonia ? 'Avalonia' : 'WPF';
        const btn = el('button', { title: c.root }, `选 ${tag} (PID ${c.pid || '?'})`);
        btn.addEventListener('click', async () => {
          const res = await rpc('pet.alignPaths', { petRoot: c.root, stateFilePath: '' });
          showNotice(res && res.ok ? (res.message || '已切换并对齐') : ((res && res.error) || '对齐失败'));
          await loadState();
        });
        candBox.appendChild(btn);
      }
    }

    const cfg = state.cfg || {};
    $('chkPrivacyMode').checked = Boolean(cfg.privacyMode);
    $('chkAutoDnd').checked = cfg.autoDndFullscreen !== false;
    $('chkManualDnd').checked = Boolean(cfg.manualDnd);
    setInputIfNotFocused('numStuck', cfg.stuckMinutes ?? 10);
    $('chkAutoStart').checked = Boolean(cfg.autoStart);
    $('chkAutoSwitch').checked = Boolean(cfg.autoSwitch);
    $('chkMiniMode').checked = Boolean(cfg.miniMode);
    $('chkStartToast').checked = Boolean(cfg.showStartToast);
    $('chkProgressToast').checked = Boolean(cfg.showProgressToast);
    $('chkFinishToast').checked = Boolean(cfg.showFinishToast);
    setInputIfNotFocused('numDwell', cfg.minDwellSeconds ?? 9);
    setInputIfNotFocused('numFallback', cfg.fallbackPollSeconds ?? 60);

    const rep = state.dailyReport || {};
    const mins = Math.round((Number(rep.totalDurationMs) || 0) / 60000);
    const durText = mins >= 60 ? `${Math.floor(mins / 60)} 小时 ${mins % 60} 分钟` : `${mins} 分钟`;
    const reportLines = [
      `今日运行：${rep.startedCount || 0} 个任务（已完成 ${rep.completedCount || 0}）`,
      `累计时长：${durText}`,
      `执行失败：${rep.failedCount || 0} 个`,
    ];
    const reportBox = $('dailyReportBox');
    clearChildren(reportBox);
    for (const line of reportLines) {
      reportBox.appendChild(el('div', null, line));
    }
    dailyReportText = `【Orca 今日战报 ${rep.date || ''}】\n` + reportLines.join('\n');

    const curStyle = String(cfg.countStyle || 'A').toUpperCase();
    document.querySelectorAll('#countStyleGroup .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.style === curStyle);
    });

    const curTheme = String(cfg.panelTheme || 'orca').toLowerCase();
    applyPanelTheme(curTheme);
    document.querySelectorAll('#panelThemeGroup .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.theme === curTheme);
    });

    // Reload skin cards & thumbnails automatically whenever petRoot or skin list/selection changes
    const skinsArr = Array.isArray(state.skins) ? state.skins : [];
    const skinsSig = JSON.stringify({
      root: curPetRoot,
      active: cfg.skinId || '',
      items: skinsArr.map((s) => [s.id, s.displayName, s.builtin, s.forText || '', Boolean(s.thumbDataUrl)]),
    });
    const mappingFocused = $('mappingList') && $('mappingList').contains(document.activeElement);
    const rootChanged = curPetRoot !== lastPetRoot;
    lastPetRoot = curPetRoot;

    if (rootChanged || (skinsSig !== lastSkinsSig && !mappingFocused)) {
      lastSkinsSig = skinsSig;
      const grid = $('skinGrid');
      const mapList = $('mappingList');
      clearChildren(grid);
      clearChildren(mapList);

      for (const skin of skinsArr) {
        const card = el('div', { class: 'skin-card' + (skin.id === cfg.skinId ? ' active' : '') });
        const thumb = el('div', { class: 'thumb' });
        if (typeof skin.thumbDataUrl === 'string' && SAFE_PNG_DATA_URL.test(skin.thumbDataUrl)) {
          const img = el('img', { alt: String(skin.displayName || skin.id || '') });
          img.setAttribute('src', skin.thumbDataUrl);
          thumb.appendChild(img);
        } else {
          thumb.appendChild(createBuiltinThumbSvg(skin.builtin));
        }
        card.appendChild(thumb);
        card.appendChild(el('div', { class: 'skin-name' }, skin.displayName || skin.id));
        card.appendChild(el('div', { class: 'skin-tag' }, skin.forText || '手动皮肤'));

        card.addEventListener('click', async () => {
          await saveCfg({ skinId: skin.id }, `已切换皮肤：${skin.displayName || skin.id}`);
          await loadState();
        });
        grid.appendChild(card);

        const row = el('div', { class: 'map-row' });
        row.appendChild(el('div', { class: 'map-label', title: skin.id }, skin.displayName || skin.id));
        const inp = el('input', { type: 'text', placeholder: '留空 / bot:名 / workspace:名' });
        inp.value = skin.forText || '';
        inp.addEventListener('change', async () => {
          await rpc('pet.updateSkinMapping', { skinId: skin.id, forText: inp.value });
          showNotice(`已保存 ${skin.displayName || skin.id} 映射`);
          await loadState();
        });
        row.appendChild(inp);
        mapList.appendChild(row);
      }
    }
  }

  async function loadState(silent = false) {
    if (isLoadingState) return;
    isLoadingState = true;
    try {
      const state = await rpc('pet.getState');
      render(state);
    } catch (err) {
      if (!silent) {
        $('procText').textContent = '读取失败：' + (err && err.message ? err.message : String(err));
      }
    } finally {
      isLoadingState = false;
    }
  }

  function startAutoRefresh() {
    if (autoRefreshTimer || document.hidden) return;
    autoRefreshTimer = setInterval(() => {
      if (!document.hidden) void loadState(true);
    }, AUTO_REFRESH_MS);
  }

  function stopAutoRefresh() {
    if (autoRefreshTimer) {
      clearInterval(autoRefreshTimer);
      autoRefreshTimer = null;
    }
  }

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      stopAutoRefresh();
    } else {
      void loadState(true);
      startAutoRefresh();
    }
  });
  window.addEventListener('focus', () => {
    if (!document.hidden) void loadState(true);
  });
  window.addEventListener('beforeunload', stopAutoRefresh);

  $('btnRefresh').addEventListener('click', loadState);
  $('btnStart').addEventListener('click', async () => { await rpc('pet.control', { action: 'start' }); showNotice('已发送启动指令'); setTimeout(loadState, 600); });
  $('btnRestart').addEventListener('click', async () => { await rpc('pet.control', { action: 'restart' }); showNotice('正在重启宠物'); setTimeout(loadState, 900); });
  $('btnStop').addEventListener('click', async () => { await rpc('pet.control', { action: 'stop' }); showNotice('已退出宠物'); setTimeout(loadState, 500); });
  $('btnResetPos').addEventListener('click', async () => {
    const res = await rpc('pet.control', { action: 'resetPosition' });
    showNotice(res && res.ok ? '已复位到右下角' : '未定位到宠物目录，请先在「路径与同步」一键对齐');
  });

  $('btnAlignPaths').addEventListener('click', async () => {
    const res = await rpc('pet.alignPaths', {
      petRoot: $('inpPetRoot').value.trim(),
      stateFilePath: $('inpStatePath').value.trim(),
    });
    if (res && res.ok) {
      showNotice(res.message || '路径已对齐并同步写入 cfg');
      await loadState();
    } else {
      showNotice((res && res.error) || '路径对齐失败，请检查目录');
    }
  });

  $('btnCopyReport').addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(dailyReportText || '');
      showNotice('已复制今日 3 行战报');
    } catch {
      showNotice('复制失败，请手动选中复制');
    }
  });

  $('chkPrivacyMode').addEventListener('change', (e) => saveCfg({ privacyMode: e.target.checked }, e.target.checked ? '已开启隐私打码' : '已关闭隐私打码'));
  $('chkAutoDnd').addEventListener('change', (e) => saveCfg({ autoDndFullscreen: e.target.checked }, '已更新全屏勿扰'));
  $('chkManualDnd').addEventListener('change', (e) => saveCfg({ manualDnd: e.target.checked }, e.target.checked ? '已开启勿扰' : '已关闭勿扰'));
  $('numStuck').addEventListener('change', (e) => saveCfg({ stuckMinutes: Number(e.target.value) }, '已更新卡死预警分钟数'));
  $('chkAutoStart').addEventListener('change', (e) => saveCfg({ autoStart: e.target.checked }, '已更新自启设置'));
  $('chkAutoSwitch').addEventListener('change', (e) => saveCfg({ autoSwitch: e.target.checked }, '已更新自动换肤'));
  $('chkMiniMode').addEventListener('change', (e) => saveCfg({ miniMode: e.target.checked }, '已切换迷你模式'));
  $('chkStartToast').addEventListener('change', (e) => saveCfg({ showStartToast: e.target.checked }, '已更新开始冒泡'));
  $('chkProgressToast').addEventListener('change', (e) => saveCfg({ showProgressToast: e.target.checked }, '已更新进展冒泡'));
  $('chkFinishToast').addEventListener('change', (e) => saveCfg({ showFinishToast: e.target.checked }, '已更新结束提示'));
  $('numDwell').addEventListener('change', (e) => saveCfg({ minDwellSeconds: Number(e.target.value) }, '已更新最短驻留'));
  $('numFallback').addEventListener('change', (e) => saveCfg({ fallbackPollSeconds: Number(e.target.value) }, '已更新兜底间隔'));

  document.querySelectorAll('#countStyleGroup .seg-btn').forEach((btn) => {
    btn.addEventListener('click', async () => {
      const style = btn.dataset.style;
      await saveCfg({ countStyle: style }, `已切换运行数样式：方案 ${style}`);
      await loadState();
    });
  });

  if (window.orca && typeof window.orca.on === 'function') {
    window.orca.on('theme', () => {
      const forced = document.documentElement.getAttribute('data-panel-theme');
      if (!forced) {
        document.documentElement.style.colorScheme = document.documentElement.classList.contains('dark') ? 'dark' : 'light';
      }
    });
  }

  document.querySelectorAll('#panelThemeGroup .seg-btn').forEach((btn) => {
    btn.addEventListener('click', async () => {
      const mode = btn.dataset.theme;
      applyPanelTheme(mode);
      await saveCfg({ panelTheme: mode }, `已切换面板主题：${btn.textContent}`);
      await loadState();
    });
  });

  loadState();
  startAutoRefresh();
})();
