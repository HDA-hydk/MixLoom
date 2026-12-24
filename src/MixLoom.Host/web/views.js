// MixLoom Next — 页面视图。视图只读 state、只调 actions，不直接发命令。
// 所有解释性文字一律进 data-tip，界面上不出现说明段落。

import {
  el,
  icon,
  iconButton,
  textButton,
  searchField,
  segmented,
  toggleChip,
  switchRow,
  showMenu,
  showConfirm,
  markDragging,
  liveCommit
} from './ui.js';

const SVG_NS = 'http://www.w3.org/2000/svg';

const KIND_LABEL = {
  microphone: '麦克风',
  appTakeover: '应用',
  deviceLoopback: '监听'
};

const FILTER_KIND = {
  app: 'appTakeover',
  mic: 'microphone',
  loopback: 'deviceLoopback'
};

const ADD_ALL_LABEL = {
  all: '输入',
  app: '应用',
  mic: '麦克风',
  loopback: '扬声器监听'
};

function displayName(item) {
  return item.alias?.trim() || item.name;
}

/** 连线视图里每个输入一个稳定颜色，便于在交叉的线里认出同源。 */
const WIRE_COLORS = ['#4c9aff', '#3ecf8e', '#f0a35e', '#b98cff', '#4fd1e0', '#ff7b93', '#96c94a', '#e0c04f'];

function inputColorOf(state, inputId) {
  const index = state.snapshot.inputs.findIndex((item) => item.id === inputId);
  return WIRE_COLORS[(index < 0 ? 0 : index) % WIRE_COLORS.length];
}

function inputIcon(kind) {
  if (kind === 'appTakeover') return 'app';
  // 扬声器监听采的是「正在播放的声音」，图标用耳机区分于麦克风。
  if (kind === 'deviceLoopback') return 'headphone';
  return 'mic';
}

/* ---------- 贝塞尔工具：连线从某一端回缩 / 展开 ---------- */

function lerpPoint(a, b, t) {
  return [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t];
}

/** de Casteljau 切分三次贝塞尔，返回 [0,t] 与 [t,1] 两段。 */
function splitCubic(points, t) {
  const [p0, p1, p2, p3] = points;
  const a = lerpPoint(p0, p1, t);
  const b = lerpPoint(p1, p2, t);
  const c = lerpPoint(p2, p3, t);
  const d = lerpPoint(a, b, t);
  const e = lerpPoint(b, c, t);
  const f = lerpPoint(d, e, t);
  return { left: [p0, a, d, f], right: [f, e, c, p3] };
}

/** 取 [t0,t1] 这一段；两端重合时返回 null，表示这一帧不用画。 */
function subCubic(points, t0, t1) {
  const start = Math.max(0, Math.min(1, t0));
  const end = Math.max(0, Math.min(1, t1));
  if (start <= 0.0005 && end >= 0.9995) return points;
  if (end - start <= 0.0005) return null;

  const left = splitCubic(points, end).left;
  if (start <= 0.0005) return left;
  return splitCubic(left, start / end).right;
}

function cubicPath(points) {
  const [p0, p1, p2, p3] = points.map(([x, y]) => `${x.toFixed(1)} ${y.toFixed(1)}`);
  return `M ${p0} C ${p1}, ${p2}, ${p3}`;
}

const MIN_DB = -60;
const MAX_DB = 12;

function gainToDb(gain) {
  if (!(gain > 0.0005)) return MIN_DB;
  return Math.max(MIN_DB, Math.min(MAX_DB, 20 * Math.log10(gain)));
}

function dbToGain(db) {
  if (db <= MIN_DB + 0.01) return 0;
  return Math.pow(10, Math.min(MAX_DB, db) / 20);
}

function dbLabel(gain) {
  if (!(gain > 0.0005)) return '-∞';
  const db = gainToDb(gain);
  return `${db > 0 ? '+' : ''}${db.toFixed(1)} dB`;
}

/**
 * 统一的 dB 推子：数值直接是 dB，拖动符合听感；双击复位到 0 dB。
 * onChange 回传的是引擎使用的线性增益。
 */
function createGainSlider({ gain, onChange }) {
  const wrap = el('div', 'gain');
  const slider = el('input', 'gain-slider');
  slider.type = 'range';
  slider.min = String(MIN_DB);
  slider.max = String(MAX_DB);
  slider.step = '0.5';
  slider.value = String(gainToDb(gain).toFixed(1));
  slider.dataset.tip = '音量（dB），双击复位';

  slider.addEventListener('pointerdown', () => markDragging(true));
  const label = el('span', 'gain-db num', dbLabel(gain));
  const render = (db) => {
    const linear = dbToGain(db);
    label.textContent = dbLabel(linear);
    return linear;
  };

  slider.addEventListener('input', () => render(Number(slider.value)));
  liveCommit(slider, (db) => onChange(render(db)));
  slider.addEventListener('dblclick', (event) => {
    event.preventDefault();
    event.stopPropagation();
    slider.value = '0';
    label.textContent = dbLabel(1);
    onChange(1);
  });

  wrap.append(slider, label);
  return wrap;
}

/**
 * 矩阵与连线用的极简推子：细轨道只显示滑块位置，不填充；
 * 电平作为轨道背景，滑块是竖着的胶囊。
 */
function createFader({ gain, level = 0, enabled = true, meter = null, onChange }) {
  const wrap = el('div', 'fader');

  const meterEl = el('div', 'fader-meter');
  const fill = el('span', 'fader-meter-fill');
  const peak = el('span', 'fader-peak');
  meterEl.append(fill, peak);
  const initial = Math.round(Math.max(0, Math.min(1, level)) * 1000) / 1000;
  fill.dataset.level = String(initial);
  fill.style.transform = `scaleX(${initial})`;
  fill._shown = initial;
  fill._target = initial;
  peak.style.left = `${(initial * 100).toFixed(1)}%`;
  if (meter) trackMeter(meter.kind, meter.id, fill, { peak });

  let usable = enabled;

  const slider = el('input', 'fader-input');
  slider.type = 'range';
  slider.min = String(MIN_DB);
  slider.max = String(MAX_DB);
  slider.step = '0.5';
  slider.value = String(gainToDb(gain).toFixed(1));
  slider.disabled = !enabled;
  slider.dataset.tip = enabled ? `音量 ${dbLabel(gain)}，双击复位` : '连接后可调音量';

  slider.addEventListener('pointerdown', () => markDragging(true));
  slider.addEventListener('input', () => {
    slider.dataset.tip = `音量 ${dbLabel(dbToGain(Number(slider.value)))}，双击复位`;
  });
  liveCommit(slider, (db) => onChange(dbToGain(db)));
  slider.addEventListener('dblclick', (event) => {
    event.preventDefault();
    event.stopPropagation();
    if (!usable) return;
    slider.value = '0';
    slider.dataset.tip = `音量 ${dbLabel(1)}，双击复位`;
    onChange(1);
  });
  slider.addEventListener('click', (event) => event.stopPropagation());
  slider.addEventListener('mousedown', (event) => event.stopPropagation());

  /** 外部（推送/其它页面）改了增益时同步滑块位置；正在拖这一个推子时不动，避免抢手。 */
  wrap.syncGain = (next) => {
    const db = gainToDb(next);
    if (Math.abs(Number(slider.value) - db) < 0.05) return;
    if (document.activeElement === slider) return;
    slider.value = String(db.toFixed(1));
    slider.dataset.tip = usable ? `音量 ${dbLabel(next)}，双击复位` : '连接后可调音量';
  };

  wrap.syncEnabled = (next) => {
    if (usable === next) return;
    usable = next;
    slider.disabled = !next;
    slider.dataset.tip = next ? `音量 ${dbLabel(dbToGain(Number(slider.value)))}，双击复位` : '连接后可调音量';
  };

  wrap.append(meterEl, slider);
  return wrap;
}

function matches(text, query) {
  return !query || text.toLowerCase().includes(query);
}

/* ---------------- 排序 ---------------- */

const SORT_OPTIONS = [
  { value: 'name', label: '按名称' },
  { value: 'type', label: '按类型（软件→监听→麦克风）', inputsOnly: true },
  { value: 'usage', label: '按使用时间' },
  { value: 'volume', label: '按平均音量' }
];

/** 类型排序的固定次序：应用接管（软件） → 扬声器监听 → 麦克风。 */
function typeRank(item) {
  if (item.kind === 'appTakeover') return 0;
  if (item.kind === 'deviceLoopback') return 1;
  if (item.kind === 'microphone') return 2;
  return 3;
}

/** 输入、输出、连接各自记自己的排序方式，互不影响。 */
function sortKeyOf(state, scope) {
  return state.sort?.[scope] ?? 'name';
}

function compareByName(a, b) {
  return displayName(a).localeCompare(displayName(b), 'zh-Hans-CN');
}

function compareUsage(a, b) {
  const diff = Number(Boolean(b.active)) - Number(Boolean(a.active));
  if (diff !== 0) return diff;

  const ta = Date.parse(a.lastActiveAt ?? '') || 0;
  const tb = Date.parse(b.lastActiveAt ?? '') || 0;
  return tb - ta;
}

/** 排序只作用于可见条目；隐藏项由各视图统一压到最后。scope 取 input / output / connection。 */
function sortEntries(state, items, scope = 'input') {
  const list = [...items];
  const key = sortKeyOf(state, scope);

  if (key === 'type') {
    list.sort((a, b) => typeRank(a) - typeRank(b) || compareByName(a, b));
  } else if (key === 'usage') {
    list.sort((a, b) => compareUsage(a, b) || compareByName(a, b));
  } else if (key === 'volume') {
    list.sort((a, b) => (Number(b.avgLevel) || 0) - (Number(a.avgLevel) || 0) || compareByName(a, b));
  } else {
    list.sort(compareByName);
  }

  return list;
}

function sortConnections(state, rows) {
  const list = [...rows];
  const label = (row) => `${displayName(row.input)} → ${displayName(row.output)}`;
  const key = sortKeyOf(state, 'connection');

  if (key === 'usage') {
    list.sort((a, b) =>
      compareUsage(a.connection, b.connection) || label(a).localeCompare(label(b), 'zh-Hans-CN'));
  } else if (key === 'volume') {
    list.sort((a, b) =>
      (Number(b.connection.avgLevel) || 0) - (Number(a.connection.avgLevel) || 0) ||
      label(a).localeCompare(label(b), 'zh-Hans-CN'));
  } else {
    list.sort((a, b) => label(a).localeCompare(label(b), 'zh-Hans-CN'));
  }

  return list;
}

function sortButton(ctx, scope = 'input', label = '排序') {
  const options = SORT_OPTIONS.filter((option) => !option.inputsOnly || scope === 'input');
  return textButton(label, {
    icon: 'sort',
    onClick: (event) => {
      showMenu(event.currentTarget, options.map((option) => ({
        label: `${sortKeyOf(ctx.state, scope) === option.value ? '✓ ' : ''}${option.label}`,
        onSelect: () => {
          ctx.state.sort = { ...ctx.state.sort, [scope]: option.value };
          ctx.update();
        }
      })));
    }
  });
}

function emptyState(iconName, title, actionNodes) {
  const box = el('div', 'empty');
  box.append(icon(iconName, 'empty-icon'));
  box.append(el('div', 'empty-title', title));
  if (actionNodes && actionNodes.length) {
    const actions = el('div', 'empty-actions');
    actions.append(...actionNodes);
    box.append(actions);
  }
  return box;
}

function viewShell(toolbar, body) {
  const root = el('section', 'view');
  if (toolbar) root.append(toolbar);
  root.append(body);
  return root;
}

function spacer() {
  return el('div', 'toolbar-spacer');
}

function muteButton(item, onClick) {
  const button = iconButton(
    item.muted ? 'speaker-mute' : 'speaker',
    item.muted ? '取消静音' : '静音',
    onClick
  );
  button.classList.toggle('is-alert', item.muted);
  return button;
}

function gainControl(item, kind, ctx) {
  return createGainSlider({
    gain: item.gain,
    onChange: (gain) => {
      const patch = { gain };
      if (kind === 'input') ctx.actions.patchInput(item.id, patch);
      else ctx.actions.patchOutput(item.id, patch);
    }
  });
}

function badgesFor(item, kind) {
  const wrap = el('div', 'item-badges');
  if (kind === 'input') {
    wrap.append(el('span', 'badge', KIND_LABEL[item.kind] ?? '输入'));
  } else if (item.isDefault) {
    wrap.append(el('span', 'badge is-accent', '默认'));
  }

  if (!item.online) wrap.append(el('span', 'badge is-warn', '未接入'));
  if (item.disabled) wrap.append(el('span', 'badge', '已禁用'));
  if (item.hidden) wrap.append(el('span', 'badge', '已隐藏'));
  return wrap;
}

/* ---------------- 总览：矩阵 / 连线 ---------------- */

export function overviewView(ctx) {
  const { state } = ctx;
  const wiring = state.overviewMode === 'wiring';

  const toolbar = el('div', 'view-toolbar');
  toolbar.append(segmented(
    [
      { value: 'matrix', label: '矩阵', icon: 'grid' },
      { value: 'wiring', label: '连线', icon: 'link' }
    ],
    state.overviewMode,
    (value) => {
      state.overviewMode = value;
      ctx.remount();
    }
  ));

  toolbar.append(searchField(state.search.overview, '搜索输入或输出', (value) => {
    state.search.overview = value;
    update();
  }));

  toolbar.append(toggleChip('仅已连接', state.onlyConnected, (next) => {
    state.onlyConnected = next;
    update();
  }));

  toolbar.append(toggleChip('显示断开的设备/应用', state.showOffline, (next) => {
    state.showOffline = next;
    update();
  }));

  toolbar.append(sortButton(ctx, 'input', '输入排序'));
  toolbar.append(sortButton(ctx, 'output', '输出排序'));
  toolbar.append(spacer());
  toolbar.append(textButton('输入', {
    icon: 'plus',
    tip: '添加输入',
    onClick: () => ctx.actions.addInputDialog()
  }));
  toolbar.append(textButton('输出', {
    icon: 'plus',
    tip: '添加输出',
    onClick: () => ctx.actions.addOutputDialog()
  }));

  const body = el('div', 'view-body');
  body.classList.add(wiring ? 'is-wiring' : 'is-matrix');

  let disposeChild = null;
  let matrix = null;
  let matrixKey = '';

  function captureScroll() {
    const matrixWrap = body.querySelector('.matrix-wrap');
    if (matrixWrap) {
      return { matrix: { left: matrixWrap.scrollLeft, top: matrixWrap.scrollTop } };
    }

    return { wire: Array.from(body.querySelectorAll('.wire-list'), (node) => node.scrollTop) };
  }

  function restoreScroll(saved) {
    const matrixWrap = body.querySelector('.matrix-wrap');
    if (saved.matrix && matrixWrap) {
      matrixWrap.scrollLeft = saved.matrix.left;
      matrixWrap.scrollTop = saved.matrix.top;
    }

    if (saved.wire) {
      body.querySelectorAll('.wire-list').forEach((node, index) => {
        if (saved.wire[index] != null) node.scrollTop = saved.wire[index];
      });
    }
  }

  function disposeMatrix() {
    matrix?.dispose();
    matrix = null;
    matrixKey = '';
  }

  function update() {
    const saved = captureScroll();
    const started = performance.now();

    if (state.overviewMode === 'wiring') {
      disposeMatrix();
      disposeChild?.();
      resetMeterNodes();
      const built = buildWiring(ctx);
      body.replaceChildren(built.el);
      disposeChild = built.dispose;
      restoreScroll(saved);
      // 重建后立刻画一次：否则新 SVG 会空一帧，看起来像连线闪了一下。
      built.mounted?.();
      logCost(started, '连线重建');
      return;
    }

    const layout = matrixLayout(ctx);
    if (layout.empty) {
      disposeMatrix();
      body.replaceChildren(emptyMatrixState(ctx, layout.empty));
      restoreScroll(saved);
      logCost(started, '矩阵空态');
      return;
    }

    // 结构没变（只是增益、静音、电平、在线状态变化）时只打补丁，不重建上千个单元格。
    if (!matrix || layout.key !== matrixKey) {
      disposeMatrix();
      resetMeterNodes();
      matrix = buildMatrix(ctx, layout);
      matrixKey = layout.key;
      body.replaceChildren(matrix.el);
    } else {
      matrix.patch(layout);
    }

    restoreScroll(saved);
    logCost(started, `矩阵同步 ${layout.rowItems.length}x${layout.colItems.length}`);
  }

  function logCost(started, tag) {
    const cost = performance.now() - started;
    if (cost > 12) ctx.perf?.('warn', `[perf] ${tag} ${cost.toFixed(1)}ms`);
  }

  update();
  return {
    el: viewShell(toolbar, body),
    update,
    dispose: () => {
      disposeChild?.();
      disposeChild = null;
      disposeMatrix();
      resetMeterNodes();
    }
  };
}

function emptyMatrixState(ctx, mode) {
  if (mode === 'none') {
    return emptyState('grid', '还没有输入和输出', [
      textButton('添加输入', { icon: 'plus', primary: true, onClick: () => ctx.actions.addInputDialog() }),
      textButton('添加输出', { icon: 'plus', onClick: () => ctx.actions.addOutputDialog() })
    ]);
  }

  return emptyState(
    mode === 'input' ? 'mic' : 'speaker',
    mode === 'input' ? '没有匹配的输入' : '没有匹配的输出',
    [
      textButton('清除筛选', {
        onClick: () => {
          ctx.state.search.overview = '';
          ctx.state.onlyConnected = false;
          ctx.remount();
        }
      })
    ]
  );
}

/**
 * 计算矩阵这一帧要显示哪些行列，并给出结构签名。
 * 签名不含顺序：换排序走增量重排（不重建表格），避免整表闪一下。
 */
function matrixLayout(ctx) {
  const { state } = ctx;
  const snapshot = state.snapshot;
  const query = state.search.overview.trim().toLowerCase();

  if (snapshot.inputs.length === 0 && snapshot.outputs.length === 0) return { empty: 'none' };

  const connectedInputs = new Set(snapshot.connections.map((item) => item.inputId));
  const connectedOutputs = new Set(snapshot.connections.map((item) => item.outputId));

  const inputMatched = sortEntries(state, snapshot.inputs
    .filter((item) => state.showOffline || item.online)
    .filter((item) => matches(`${displayName(item)} ${item.name}`, query))
    .filter((item) => !state.onlyConnected || connectedInputs.has(item.id)), 'input');
  const outputMatched = sortEntries(state, snapshot.outputs
    .filter((item) => state.showOffline || item.online)
    .filter((item) => matches(`${displayName(item)} ${item.name}`, query))
    .filter((item) => !state.onlyConnected || connectedOutputs.has(item.id)), 'output');

  if (inputMatched.length === 0 || outputMatched.length === 0) {
    return { empty: inputMatched.length === 0 ? 'input' : 'output' };
  }

  const rowsExpanded = state.expanded.matrixRows || query.length > 0;
  const colsExpanded = state.expanded.matrixCols || query.length > 0;

  const shownInputs = inputMatched.filter((item) => !item.hidden);
  const hiddenInputs = inputMatched.filter((item) => item.hidden);
  const shownOutputs = outputMatched.filter((item) => !item.hidden);
  const hiddenOutputs = outputMatched.filter((item) => item.hidden);

  const rowItems = rowsExpanded ? [...shownInputs, ...hiddenInputs] : shownInputs;
  const colItems = colsExpanded ? [...shownOutputs, ...hiddenOutputs] : shownOutputs;

  const key = [
    query,
    state.onlyConnected ? 1 : 0,
    state.showOffline ? 1 : 0,
    rowsExpanded ? 1 : 0,
    colsExpanded ? 1 : 0,
    rowItems.map((item) => item.id).sort().join('|'),
    colItems.map((item) => item.id).sort().join('|')
  ].join('#');

  return { key, rowItems, colItems, hiddenInputs, hiddenOutputs, rowsExpanded, colsExpanded, query };
}

/* ----- 矩阵 ----- */

function buildMatrix(ctx, layout) {
  const buildStarted = performance.now();
  const { state } = ctx;
  const { rowItems, colItems, hiddenInputs, hiddenOutputs, rowsExpanded, colsExpanded, query } = layout;
  const showRowTail = hiddenInputs.length > 0;
  const showColTail = hiddenOutputs.length > 0;

  const table = el('table', 'matrix');
  const thead = el('thead');
  const headRow = el('tr');
  headRow.append(el('th', 'corner'));

  const colHeads = new Map();
  for (const output of colItems) {
    colHeads.set(output.id, buildColHead(output, headRow, ctx));
  }

  if (showColTail) {
    headRow.append(tailColumn(
      hiddenOutputs.length,
      colsExpanded,
      !query && hiddenOutputs.length > 0,
      query.length > 0
        ? null
        : () => {
          state.expanded.matrixCols = !colsExpanded;
          ctx.update();
        }
    ));
  }

  thead.append(headRow);
  table.append(thead);

  const tbody = el('tbody');
  const columnCount = colItems.length + (showColTail ? 1 : 0);

  if (rowItems.length === 0) {
    const tr = el('tr');
    const th = el('th', 'row-head');
    th.append(el('span', 'row-empty', '无'));
    const td = el('td', 'matrix-empty');
    td.colSpan = Math.max(columnCount, 1);
    td.append(el('span', null, '所有输入都已隐藏'));
    tr.append(th, td);
    tbody.append(tr);
  }

  // 行尾（隐藏项折叠）先建好，作为后续插行的锚点。
  let rowTail = null;
  if (showRowTail) {
    rowTail = el('tr', 'tail-row');
    const th = el('th', 'row-head');
    const button = el('button', 'tail-btn');
    button.type = 'button';
    button.append(icon('chevron', rowsExpanded ? 'is-flipped' : ''));
    button.append(el('span', null, rowsExpanded ? '收起隐藏项' : `${hiddenInputs.length} 项已隐藏`));
    button.addEventListener('click', () => {
      state.expanded.matrixRows = !rowsExpanded;
      ctx.update();
    });
    th.append(button);

    const td = el('td', 'tail-cell');
    td.colSpan = Math.max(columnCount, 1);
    rowTail.append(th, td);
    tbody.append(rowTail);
  }

  const rowNodes = new Map();
  let orderFrame = 0;
  let orderToken = 0;
  let fillFrame = 0;
  let fillStep = 0;
  let lastRowOrder = rowItems.map((item) => item.id).join(',');
  let lastColOrder = colItems.map((item) => item.id).join(',');
  let pendingRowOrder = false;
  let pendingColOrder = false;
  let currentLayout = layout;

  function connectionOfMap() {
    return new Map(state.snapshot.connections.map((item) => [`${item.inputId}|${item.outputId}`, item]));
  }

  // 行骨架（行头 + 推子）一次建好；单元格按列/行分帧填，避免一次性卡住主线程。
  for (const input of rowItems) {
    const row = buildRowShell(input, ctx, showColTail);
    rowNodes.set(input.id, row);
    tbody.insertBefore(row.tr, rowTail);
  }

  const shellCost = performance.now() - buildStarted;
  if (shellCost > 8) {
    ctx.perf?.('warn', `[perf] 矩阵骨架 ${shellCost.toFixed(1)}ms ${rowItems.length}x${colItems.length}`);
  }

  /** 只更新变化的部分：顺序、类名、标签、推子位置，绝不重建单元格。 */
  function patch(layout) {
    const patchAt = performance.now();
    currentLayout = layout;
    const snapshot = state.snapshot;
    const inputMap = new Map(snapshot.inputs.map((item) => [item.id, item]));
    const outputMap = new Map(snapshot.outputs.map((item) => [item.id, item]));
    const connections = connectionOfMap();

    const colOrder = layout.colItems.map((item) => item.id).join(',');
    if (colOrder !== lastColOrder) {
      // 列头节点少，一次排完；行里的单元格交给分帧队列。
      for (const item of layout.colItems) {
        const node = colHeads.get(item.id);
        if (node) headRow.insertBefore(node.th, colTailAnchor);
      }
      pendingColOrder = true;
    }

    for (const item of layout.colItems) {
      const node = colHeads.get(item.id);
      const output = outputMap.get(item.id);
      if (node && output) applyColState(node, output);
    }

    const rowOrder = layout.rowItems.map((item) => item.id).join(',');
    if (rowOrder !== lastRowOrder) pendingRowOrder = true;
    if (pendingRowOrder || pendingColOrder) queueReorder(layout, rowOrder);

    for (const [inputId, row] of rowNodes) {
      const input = inputMap.get(inputId);
      if (input) applyRowState(row, input);
      row.cells.forEach((cell, outputId) => {
        cell.patch(connections.get(`${inputId}|${outputId}`) ?? null);
      });
    }

    const patchCost = performance.now() - patchAt;
    if (patchCost > 8) {
      ctx.perf?.('warn', `[perf] 矩阵补丁 ${patchCost.toFixed(1)}ms`);
    }
  }

  /**
   * 分帧重排行与行内单元格：可见区域先排，其余按显示顺序补齐。
   * 一次移动上千个节点会卡住主线程，这里每帧只处理几行。
   */
  function queueReorder(layout, rowOrder) {
    orderToken += 1;
    const token = orderToken;
    if (orderFrame) cancelAnimationFrame(orderFrame);
    orderFrame = 0;

    lastRowOrder = rowOrder;
    lastColOrder = layout.colItems.map((item) => item.id).join(',');

    const items = layout.rowItems;
    if (items.length === 0) {
      pendingRowOrder = false;
      pendingColOrder = false;
      return;
    }

    // 先算出可见行区间（行高与表头高度跟 CSS 变量 --matrix-row / thead 一致）。
    const rowHeight = 64;
    const headHeight = 92;
    const scrollTop = Math.max(0, wrap.scrollTop - headHeight);
    const first = Math.max(0, Math.floor(scrollTop / rowHeight) - 1);
    const last = Math.min(items.length - 1, Math.ceil((scrollTop + wrap.clientHeight) / rowHeight));

    const indices = [];
    const queued = new Set();
    for (let i = first; i <= last; i += 1) {
      indices.push(i);
      queued.add(i);
    }
    for (let i = 0; i < items.length; i += 1) {
      if (!queued.has(i)) indices.push(i);
    }

    const moveRows = pendingRowOrder;
    const moveCols = pendingColOrder;
    let cursor = 0;

    const step = () => {
      orderFrame = 0;
      if (token !== orderToken) return;

      const end = Math.min(cursor + 3, indices.length);
      for (; cursor < end; cursor += 1) {
        const index = indices[cursor];
        const node = rowNodes.get(items[index].id);
        if (!node) continue;

        if (moveRows) {
          const next = items[index + 1];
          const anchor = next ? rowNodes.get(next.id)?.tr ?? rowTail : rowTail;
          if (node.tr.nextElementSibling !== anchor) tbody.insertBefore(node.tr, anchor);
        }

        if (moveCols && !cellsInOrder(node, layout.colItems)) {
          const tail = node.tr.querySelector('.cell-wrap.is-tail');
          for (const item of layout.colItems) {
            const cell = node.cells.get(item.id);
            if (cell) node.tr.insertBefore(cell.td, tail);
          }
        }
      }

      if (cursor < indices.length) {
        orderFrame = requestAnimationFrame(step);
        return;
      }

      pendingRowOrder = false;
      pendingColOrder = false;
    };

    step();
  }

  /** 行内单元格已经和列序一致时不动 DOM，省掉大量无意义的移动。 */
  function cellsInOrder(row, colItems) {
    let node = row.tr.children[1];
    for (const item of colItems) {
      if (!node || node.dataset.outputId !== item.id) return false;
      node = node.nextElementSibling;
    }

    return true;
  }

  const colTailAnchor = showColTail ? headRow.lastElementChild : null;

  table.append(tbody);
  const wrap = el('div', 'matrix-wrap');
  wrap.append(table);
  enablePan(wrap);

  // 行多就按列填、列多就按行填，从第一行第一列开始。
  // 实测这几十个格子每帧只花 1～2ms，帧数太多反而会看到"空白再长出来"，所以每帧多填一些。
  const cellsPerFrame = 200;
  const byColumn = rowItems.length > colItems.length;
  const totalCells = rowItems.length * colItems.length;
  const fillStats = { frames: 0, total: 0, max: 0, maxGap: 0, last: 0 };

  function fillCells() {
    fillFrame = 0;
    const frameAt = performance.now();
    const gap = fillStats.last ? frameAt - fillStats.last : 0;
    fillStats.last = frameAt;

    const connections = connectionOfMap();
    let budget = cellsPerFrame;

    // 按列（或行）顺序连续填，预算用完就交给下一帧，跨列也不会重新开始。
    while (fillStep < totalCells && budget > 0) {
      const rowIndex = byColumn ? fillStep % rowItems.length : Math.floor(fillStep / colItems.length);
      const colIndex = byColumn ? Math.floor(fillStep / rowItems.length) : fillStep % colItems.length;
      fillStep += 1;
      budget -= 1;

      const input = rowItems[rowIndex];
      const output = colItems[colIndex];
      const row = rowNodes.get(input.id);
      if (!row || row.cells.has(output.id)) continue;

      const cell = matrixCell(input.id, output.id, row.tr, colHeads.get(output.id)?.th, ctx);
      row.cells.set(output.id, cell);
      insertCell(row, cell, output.id);
      cell.patch(connections.get(`${input.id}|${output.id}`) ?? null);
    }

    const cost = performance.now() - frameAt;
    fillStats.frames += 1;
    fillStats.total += cost;
    fillStats.max = Math.max(fillStats.max, cost);
    fillStats.maxGap = Math.max(fillStats.maxGap, gap);

    if (fillStep < totalCells) {
      fillFrame = requestAnimationFrame(fillCells);
      return;
    }

    ctx.perf?.('info', `[perf] 矩阵填充 ${fillStats.frames}帧 合计${fillStats.total.toFixed(0)}ms 最慢${fillStats.max.toFixed(1)}ms 最大间隔${fillStats.maxGap.toFixed(0)}ms 格数${totalCells}`);
  }

  fillCells();

  /**
   * 按当前列序插入单元格：填格子途中换过排序时，后补的格子也能落到正确位置。
   */
  function insertCell(row, cell, outputId) {
    const order = currentLayout.colItems;
    const index = order.findIndex((item) => item.id === outputId);
    let anchor = row.tail;
    for (let i = index + 1; i < order.length; i += 1) {
      const next = row.cells.get(order[i].id);
      if (next) {
        anchor = next.td;
        break;
      }
    }

    row.tr.insertBefore(cell.td, anchor);
  }

  return {
    el: wrap,
    patch,
    dispose() {
      orderToken += 1;
      if (orderFrame) {
        cancelAnimationFrame(orderFrame);
        orderFrame = 0;
      }
      if (fillFrame) {
        cancelAnimationFrame(fillFrame);
        fillFrame = 0;
      }
    }
  };
}

/** 列头：名称、静音、设置、输出推子。返回可被 patch 复用的句柄。 */
function buildColHead(output, headRow, ctx) {
  const { actions } = ctx;
  const th = el('th', 'col-head');
  th.dataset.outputId = output.id;

  const inner = el('div', 'col-inner');
  const name = el('button', 'col-name', displayName(output));
  name.type = 'button';
  name.addEventListener('click', () => actions.openOutputDrawer(output.id));

  const tools = el('div', 'col-tools');
  const mute = muteButton(output, () => {
    const current = ctx.state.snapshot.outputs.find((item) => item.id === output.id);
    actions.patchOutput(output.id, { muted: !current?.muted });
  });
  tools.append(mute);
  tools.append(iconButton('gear', '输出设置', () => actions.openOutputDrawer(output.id), 'tiny'));

  // 设备自己的电平与音量：和连接单元格用同一个控件，推子直接改输出增益。
  const foot = el('div', 'col-foot');
  const fader = createFader({
    gain: output.gain,
    level: output.level ?? 0,
    enabled: !output.disabled,
    meter: { kind: 'output', id: output.id },
    onChange: (gain) => actions.patchOutput(output.id, { gain })
  });
  foot.append(fader);

  inner.append(name, tools, foot);
  th.append(inner);
  headRow.append(th);

  const node = { th, nameEl: name, mute, fader, sig: '' };
  applyColState(node, output);
  return node;
}

function applyColState(node, output) {
  const muted = Boolean(output.muted);
  const sig = `${displayName(output)}|${output.alias ?? ''}|${output.online ? 1 : 0}|${output.disabled ? 1 : 0}|${muted ? 1 : 0}`;

  if (node.sig !== sig) {
    node.sig = sig;
    node.th.classList.toggle('is-dimmed', Boolean(output.disabled));
    node.th.classList.toggle('is-offline', !output.online);
    node.nameEl.textContent = displayName(output);

    const tip = output.alias ? output.name : (!output.online ? '设备未接入' : '');
    if (tip) node.nameEl.dataset.tip = tip;
    else delete node.nameEl.dataset.tip;

    setMuteState(node.mute, muted);
    node.fader.syncEnabled(!output.disabled);
  }

  node.fader.syncGain(output.gain);
}

/** 行头：图标、名称、设置、输入推子。单元格由填充队列后补。 */
function buildRowShell(input, ctx, showColTail) {
  const { actions } = ctx;

  const tr = el('tr');
  const th = el('th', 'row-head');
  th.dataset.inputId = input.id;

  const inner = el('div', 'row-inner');
  inner.append(icon(inputIcon(input.kind), 'row-icon'));

  const name = el('button', 'row-name', displayName(input));
  name.type = 'button';
  name.addEventListener('click', () => actions.openInputDrawer(input.id));
  inner.append(name);

  inner.append(iconButton('gear', '输入设置', () => actions.openInputDrawer(input.id), 'tiny'));
  th.append(inner);

  // 输入设备自己的电平与音量，推子直接改输入增益。
  const foot = el('div', 'row-foot');
  const fader = createFader({
    gain: input.gain,
    level: input.level ?? 0,
    enabled: !input.disabled,
    meter: { kind: 'input', id: input.id },
    onChange: (gain) => actions.patchInput(input.id, { gain })
  });
  foot.append(fader);
  th.append(foot);
  tr.append(th);

  const tail = showColTail ? el('td', 'cell-wrap is-tail') : null;
  if (tail) tr.append(tail);

  const node = { tr, tail, nameEl: name, fader, cells: new Map(), sig: '' };
  applyRowState(node, input);
  return node;
}

function applyRowState(node, input) {
  const sig = `${displayName(input)}|${input.alias ?? ''}|${input.online ? 1 : 0}|${input.disabled ? 1 : 0}|${input.kind}`;

  if (node.sig !== sig) {
    node.sig = sig;
    node.tr.classList.toggle('is-dimmed', Boolean(input.disabled));
    node.tr.classList.toggle('is-offline', !input.online);
    node.nameEl.textContent = displayName(input);

    let tip = '';
    if (input.alias) tip = input.name;
    else if (input.kind === 'appTakeover' && input.processPath) tip = input.processPath;
    else if (!input.online) tip = '来源未接入';
    if (tip) node.nameEl.dataset.tip = tip;
    else delete node.nameEl.dataset.tip;

    node.fader.syncEnabled(!input.disabled);
  }

  node.fader.syncGain(input.gain);
}

function setMuteState(button, muted) {
  const sig = muted ? '1' : '0';
  if (button.dataset.muted === sig) return;
  button.dataset.muted = sig;
  button.replaceChildren(icon(muted ? 'speaker-mute' : 'speaker'));
  button.dataset.tip = muted ? '取消静音' : '静音';
  button.classList.toggle('is-alert', muted);
}

/**
 * 空白处按住拖动平移矩阵。命中按钮、推子和滚动条时不接管，
 * 位移小于 3px 视为点击，双击仍然落到单元格上。
 */
function enablePan(wrap) {
  let active = false;
  let startX = 0;
  let startY = 0;
  let startLeft = 0;
  let startTop = 0;

  wrap.addEventListener('mousedown', (event) => {
    if (event.button !== 0) return;
    if (event.target.closest('button, input, select, label')) return;

    const rect = wrap.getBoundingClientRect();
    if (event.clientX >= rect.left + wrap.clientWidth || event.clientY >= rect.top + wrap.clientHeight) {
      return; // 点在滚动条上，交给浏览器。
    }

    active = true;
    startX = event.clientX;
    startY = event.clientY;
    startLeft = wrap.scrollLeft;
    startTop = wrap.scrollTop;
    wrap.classList.add('is-panning');
    document.addEventListener('mousemove', onMove);
    document.addEventListener('mouseup', onUp, { once: true });
  });

  function onMove(event) {
    if (!active) return;
    wrap.scrollLeft = startLeft - (event.clientX - startX);
    wrap.scrollTop = startTop - (event.clientY - startY);
  }

  function onUp() {
    active = false;
    wrap.classList.remove('is-panning');
    document.removeEventListener('mousemove', onMove);
  }
}

function matrixCell(inputId, outputId, rowNode, colHead, ctx) {
  const key = `${inputId}|${outputId}`;
  const td = el('td', 'cell-wrap');
  td.dataset.outputId = outputId;
  const cell = el('div', 'cell');
  cell.dataset.key = key;

  const handle = { td, connection: null, extras: null };

  // 空格子只放一个圆点：静音、设置、推子等真的连接后再建，否则上千个格子一起建会卡。
  const dot = el('span', 'cell-dot');
  dot.dataset.tip = '未连接，双击连接';
  cell.append(dot);
  td.append(cell);

  function ensureExtras() {
    if (handle.extras) return handle.extras;

    // 左上角静音，悬停才显示。点击时读当前连接，避免闭包抓住旧对象。
    const mute = iconButton('speaker', '连接后可用', null, 'cell-mute');
    mute.addEventListener('click', (event) => {
      event.stopPropagation();
      if (!handle.connection) return;
      ctx.actions.patchConnection(inputId, outputId, { muted: !handle.connection.muted });
    });
    cell.append(mute);

    // 右上角设置，悬停才显示。
    const gear = iconButton('gear', '连接后可用', null, 'cell-gear');
    gear.addEventListener('click', (event) => {
      event.stopPropagation();
      if (!handle.connection) return;
      ctx.actions.openConnectionDrawer(inputId, outputId);
    });
    cell.append(gear);

    const foot = el('div', 'cell-foot');
    const fader = createFader({
      gain: 1,
      enabled: false,
      meter: { kind: 'connection', id: key },
      onChange: (gain) => {
        if (handle.connection) ctx.actions.patchConnection(inputId, outputId, { gain });
      }
    });
    foot.append(fader);
    cell.append(foot);

    handle.extras = { mute, gear, fader };
    return handle.extras;
  }

  td.addEventListener('dblclick', (event) => {
    if (event.target.closest('button, input, .fader')) return;
    ctx.actions.toggleConnection(inputId, outputId);
  });

  // 悬停时高亮整行与整列。
  td.addEventListener('mouseenter', () => {
    rowNode.classList.add('is-hot');
    colHead?.classList.add('is-hot');
  });
  td.addEventListener('mouseleave', () => {
    rowNode.classList.remove('is-hot');
    colHead?.classList.remove('is-hot');
  });

  handle.patch = (connection) => {
    handle.connection = connection;
    const state = connection ? (connection.muted ? 'muted' : 'on') : 'off';

    if (cell.dataset.state !== state) {
      cell.dataset.state = state;
      cell.classList.toggle('is-on', state === 'on');
      cell.classList.toggle('is-muted', state === 'muted');
      dot.dataset.tip = connection
        ? (connection.muted ? '已连接 · 静音，双击断开' : '已连接，双击断开')
        : '未连接，双击连接';

      if (connection) {
        const { mute, gear, fader } = ensureExtras();
        setMuteState(mute, Boolean(connection.muted));
        mute.removeAttribute('aria-disabled');
        gear.removeAttribute('aria-disabled');
        gear.dataset.tip = '连接设置';
        fader.syncEnabled(true);
      }
    }

    if (connection) ensureExtras().fader.syncGain(connection.gain);
  };

  return handle;
}

/* ---------------- 电平 ---------------- */

/**
 * 电平节点索引：建表时登记推子的电平条，推送时直接写宽度。
 * 之前每帧对上千个单元格做 querySelector，是卡顿的主因。
 */
const meterNodes = {
  connection: new Map(),
  input: new Map(),
  output: new Map()
};

/** 连接电平的最近一次采样：连线每次重绘都用它初始化，避免重绘瞬间电平归零。 */
const connectionLevels = new Map();

/** 视图重建前清空索引，避免留下已卸载的节点。 */
export function resetMeterNodes() {
  meterNodes.connection.clear();
  meterNodes.input.clear();
  meterNodes.output.clear();
}

function trackMeter(kind, id, node, options) {
  if (options?.peak) node._peak = options.peak;
  if (options?.mode) node._meterMode = options.mode;

  let list = meterNodes[kind].get(id);
  if (!list) {
    list = [];
    meterNodes[kind].set(id, list);
  }
  list.push(node);
}

/** 峰值指示点每秒回落多少（0..1 尺度），越大小回落越快。 */
const PEAK_FALL_PER_SECOND = 0.18;

/** 电平在两帧采样之间向目标值追赶的速度（每秒），上升快、下降也快但不留台阶。 */
const RISE_RATE = 12;
const FALL_RATE = 8;

const meterAnim = { frame: 0, last: 0 };

/**
 * 消费 meters 推送：只记录目标值，真正的绘制交给常驻动画帧。
 * 推送是 10–20Hz 的离散点，直接在采样点赋值会出现"跳一段"的台阶感。
 */
export function applyMeters(payload) {
  if (!payload) return;

  const write = (kind, id, value) => {
    const nodes = meterNodes[kind].get(id);
    if (!nodes?.length) return;
    const level = Math.max(0, Math.min(1, value ?? 0));
    for (const node of nodes) node._target = level;
  };

  for (const item of payload.connections ?? []) {
    const key = `${item.inputId}|${item.outputId}`;
    const level = Math.max(0, Math.min(1, item.level ?? 0));
    connectionLevels.set(key, level);
    write('connection', key, level);
  }
  for (const item of payload.inputs ?? []) write('input', item.id, item.level);
  for (const item of payload.outputs ?? []) write('output', item.id, item.level);

  ensureMeterAnim();
}

function ensureMeterAnim() {
  if (meterAnim.frame) return;
  meterAnim.last = performance.now();
  meterAnim.frame = requestAnimationFrame(stepMeters);
}

function stepMeters(now) {
  meterAnim.frame = 0;
  const dt = Math.min(0.12, Math.max(0.001, (now - meterAnim.last) / 1000));
  meterAnim.last = now;
  let busy = false;

  for (const map of [meterNodes.connection, meterNodes.input, meterNodes.output]) {
    for (const nodes of map.values()) {
      for (const node of nodes) {
        const target = node._target ?? 0;
        const shown = node._shown ?? 0;
        let next = shown;

        if (Math.abs(target - shown) > 0.0015) {
          const rate = target > shown ? RISE_RATE : FALL_RATE;
          next = shown + (target - shown) * Math.min(1, dt * rate);
          busy = true;
        } else {
          next = target;
        }

        if (next !== node._shown) {
          node._shown = next;
          if (node._meterMode === 'glow') {
            const glow = Math.round(next * 20) / 20;
            if (node.dataset.level !== String(glow)) {
              node.dataset.level = String(glow);
              node.style.opacity = String(0.05 + glow * 0.95);
              node.style.strokeWidth = (5 + glow * 7).toFixed(1);
            }
          } else if (node._meterMode === 'wire') {
            // 连线本体也跟着电平变亮变暗，和发光保持同一个包络。
            const lit = Math.round(next * 20) / 20;
            if (node.dataset.level !== String(lit)) {
              node.dataset.level = String(lit);
              node.style.strokeOpacity = (0.3 + lit * 0.7).toFixed(2);
            }
          } else {
            node.style.transform = `scaleX(${next.toFixed(3)})`;
            node.classList.toggle('is-clip', next >= 0.995);
          }
        }

        // 峰值点：上升被电平顶住，下降按固定速度慢慢回落。
        const peakNode = node._peak;
        if (!peakNode) continue;

        const fallen = Math.max(0, (node._peakValue ?? next) - dt * PEAK_FALL_PER_SECOND);
        const peak = Math.max(next, fallen);
        node._peakValue = peak;
        if (Math.abs(peak - (node._peakShown ?? -1)) >= 0.004) {
          node._peakShown = peak;
          peakNode.style.left = `${(peak * 100).toFixed(1)}%`;
        }

        if (peak > next + 0.002) busy = true;
      }
    }
  }

  if (busy) meterAnim.frame = requestAnimationFrame(stepMeters);
}

function tailColumn(count, expanded, interactive, onClick) {
  const th = el('th', 'col-tail');
  if (!interactive) {
    th.append(icon('eye-off', 'tail-icon'));
    return th;
  }

  const button = el('button', 'tail-btn is-vertical');
  button.type = 'button';
  button.dataset.tip = expanded ? '收起隐藏的输出' : '展开隐藏的输出';
  button.append(icon('chevron', expanded ? 'is-flipped' : ''));
  button.append(el('span', 'num', String(count)));
  button.addEventListener('click', onClick);
  th.append(button);
  return th;
}

/* ----- 连线 ----- */

function buildWiring(ctx) {
  const { state, actions } = ctx;
  const snapshot = state.snapshot;
  const query = state.search.overview.trim().toLowerCase();

  const connectedInputs = new Set(snapshot.connections.map((item) => item.inputId));
  const connectedOutputs = new Set(snapshot.connections.map((item) => item.outputId));

  // 和矩阵一致：应用/设备断开后默认不列出来，否则关掉的应用会带着「未接入」一直占着列表。
  const inputs = sortEntries(state, snapshot.inputs
    .filter((item) => state.showOffline || item.online)
    .filter((item) => matches(`${displayName(item)} ${item.name}`, query))
    .filter((item) => !state.onlyConnected || connectedInputs.has(item.id)), 'input');
  const outputs = sortEntries(state, snapshot.outputs
    .filter((item) => state.showOffline || item.online)
    .filter((item) => matches(`${displayName(item)} ${item.name}`, query))
    .filter((item) => !state.onlyConnected || connectedOutputs.has(item.id)), 'output');

  if (snapshot.inputs.length === 0 && snapshot.outputs.length === 0) {
    return {
      el: emptyState('link', '还没有可以连线的端点', [
        textButton('添加输入', { icon: 'plus', primary: true, onClick: () => actions.addInputDialog() }),
        textButton('添加输出', { icon: 'plus', onClick: () => actions.addOutputDialog() })
      ]),
      dispose: null
    };
  }

  const shell = el('div', 'wiring-wrap');
  const bar = el('div', 'wire-toolbar');
  bar.append(toggleChip('始终显示连线', Boolean(state.pinWires), (next) => setPinned(next)));

  const wrap = el('div', state.pinWires ? 'wiring is-pinned' : 'wiring');
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('class', 'wire-lines');
  wrap.append(svg);

  const left = column('输入', 'mic', inputs, 'input', ctx);
  const right = column('输出', 'speaker', outputs, 'output', ctx);
  wrap.append(left.root, right.root);
  shell.append(bar, wrap);

  // 每条连线的收缩进度：1 = 完整，0 = 收回到还在屏幕里的那一端。
  const wireProgress = new Map();
  let frame = 0;
  let lastTick = 0;
  let disposed = false;

  // 只有连线视图真的挂在页面上才画：离开这个页面后不再产生任何重绘。
  const active = () => !disposed && wrap.isConnected;

  const schedule = () => {
    if (frame || disposed) return;
    frame = requestAnimationFrame((now) => {
      frame = 0;
      if (!active()) return;
      draw(now);
    });
  };

  /** 切换「始终显示」不重建视图：列表位置保留，连线按新目标走同一套进退动画。 */
  function setPinned(next) {
    if (next === state.pinWires) return;
    state.pinWires = next;
    wrap.classList.toggle('is-pinned', next);
    schedule();
  }

  function draw(now) {
    if (!active()) return;
    svg.replaceChildren();
    // 连线路径每次重绘都会重建，先把上一批的电平登记清掉，避免索引里堆积失效节点。
    meterNodes.connection.clear();

    const box = wrap.getBoundingClientRect();
    if (wrap.clientWidth === 0 || wrap.clientHeight === 0) return;
    svg.setAttribute('viewBox', `0 0 ${wrap.clientWidth} ${wrap.clientHeight}`);

    const leftBox = left.list.getBoundingClientRect();
    const rightBox = right.list.getBoundingClientRect();
    const top = Math.min(leftBox.top, rightBox.top) - box.top;
    const bottom = Math.max(leftBox.bottom, rightBox.bottom) - box.top;
    const fade = Math.max(0, Math.min(10, (bottom - top) / 4));

    // 列表外的连线不画：上下各留一小段渐隐，看起来是线钻进了列表边缘。
    const mask = `linear-gradient(to bottom, transparent ${top}px, #000 ${top + fade}px, #000 ${bottom - fade}px, transparent ${bottom}px)`;
    svg.style.maskImage = mask;
    svg.style.webkitMaskImage = mask;

    const dt = now && lastTick ? Math.min(0.1, (now - lastTick) / 1000) : 0;
    if (now) lastTick = now;

    const seen = new Set();
    let animating = false;

    for (const connection of snapshot.connections) {
      const key = `${connection.inputId}|${connection.outputId}`;
      const from = left.list.querySelector(`.node[data-id="${connection.inputId}"]`);
      const to = right.list.querySelector(`.node[data-id="${connection.outputId}"]`);
      if (!from || !to) continue;
      seen.add(key);

      const a = from.getBoundingClientRect();
      const b = to.getBoundingClientRect();
      const rawY1 = a.top + a.height / 2 - box.top;
      const rawY2 = b.top + b.height / 2 - box.top;
      const inView1 = rawY1 >= top && rawY1 <= bottom;
      const inView2 = rawY2 >= top && rawY2 <= bottom;

      const bothVisible = inView1 && inView2;
      const entry = wireProgress.get(key) ?? {
        shown: state.pinWires || bothVisible ? 1 : 0,
        side: null
      };
      if (!bothVisible) {
        // 有在屏的一端就朝那一端收；两端都在窗口外时默认从右侧收起、从左侧展开。
        entry.side = !inView1 && !inView2 ? 'output' : inView1 ? 'output' : 'input';
      }

      // 始终显示时目标永远是满线；否则要两端都在屏幕里才算满线。
      const target = state.pinWires || bothVisible ? 1 : 0;

      // 没有收缩方向（首次出现）就直接满线，不做无意义的展开动画。
      if (target === 1 && !entry.side) entry.shown = 1;

      if (dt > 0 && entry.shown !== target) {
        entry.shown += (target - entry.shown) * Math.min(1, dt * 9);
        if (Math.abs(target - entry.shown) < 0.004) entry.shown = target;
      }

      if (entry.shown >= 0.999) {
        entry.shown = 1;
        entry.side = null;
      }

      wireProgress.set(key, entry);
      if (entry.shown !== target) animating = true;

      const progress = entry.shown;
      const side = entry.side;
      if (progress <= 0.02) continue;

      const x1 = a.right - box.left;
      const x2 = b.left - box.left;
      // 始终显示时也按真实位置连出去，列表外的部分交给遮罩裁掉。
      const y1 = rawY1;
      const y2 = rawY2;
      const offset = Math.max(48, (x2 - x1) * 0.42);
      const points = [[x1, y1], [x1 + offset, y1], [x2 - offset, y2], [x2, y2]];

      let curve = points;
      if (progress < 0.999 && side) {
        // 右侧收起/展开固定左边，左侧反之；两端都在窗口外时按默认的右侧处理。
        if (side === 'input') curve = subCubic(points, 1 - progress, 1);
        else curve = subCubic(points, 0, progress);
      }
      if (!curve) continue;

      const d = cubicPath(curve);
      const color = inputColorOf(state, connection.inputId);
      const level = connectionLevels.get(key) ?? 0;

      // 发光层：轨道上叠一条更粗的半透明线，透明度与粗细跟着该连接的电平走。
      const glow = document.createElementNS(SVG_NS, 'path');
      glow.setAttribute('d', d);
      glow.setAttribute('class', 'wire-glow');
      glow.style.stroke = color;
      glow.style.opacity = String(0.05 + level * 0.95);
      glow.style.strokeWidth = (5 + level * 7).toFixed(1);
      glow._shown = level;
      glow._target = level;
      svg.append(glow);
      trackMeter('connection', key, glow, { mode: 'glow' });

      const path = document.createElementNS(SVG_NS, 'path');
      path.setAttribute('d', d);
      path.setAttribute('class', 'wire');
      path.style.stroke = color;
      path.style.strokeOpacity = (0.3 + level * 0.7).toFixed(2);
      path._shown = level;
      path._target = level;
      if (state.pickedInputId === connection.inputId) path.classList.add('is-active');
      svg.append(path);
      trackMeter('connection', key, path, { mode: 'wire' });

      const hit = document.createElementNS(SVG_NS, 'path');
      hit.setAttribute('d', d);
      hit.setAttribute('class', 'wire-hit');
      hit.addEventListener('click', () => {
        actions.openConnectionDrawer(connection.inputId, connection.outputId);
      });
      svg.append(hit);
    }

    // 已经删掉的连接不再保留进度，避免映射越积越大。
    for (const key of wireProgress.keys()) {
      if (!seen.has(key)) wireProgress.delete(key);
    }

    if (animating) schedule();
  }

  left.list.addEventListener('scroll', schedule, { passive: true });
  right.list.addEventListener('scroll', schedule, { passive: true });

  const observer = new ResizeObserver(schedule);
  observer.observe(wrap);
  observer.observe(left.list);
  observer.observe(right.list);

  schedule();
  setTimeout(schedule, 60);

  return {
    el: shell,
    mounted() {
      if (active()) draw(performance.now());
    },
    dispose() {
      disposed = true;
      observer.disconnect();
      if (frame) cancelAnimationFrame(frame);
      frame = 0;
    }
  };

  function column(title, titleIcon, items, side, viewCtx) {
    const root = el('div', side === 'input' ? 'wire-side is-input' : 'wire-side');
    const head = el('div', 'wire-head');
    head.append(icon(titleIcon, 'wire-head-icon'));
    head.append(el('span', null, title));
    head.append(el('span', 'count num', String(items.length)));
    root.append(head);

    const list = el('div', 'wire-list');
    const shown = items.filter((item) => !item.hidden);
    const hidden = items.filter((item) => item.hidden);
    const expandedKey = side === 'input' ? 'hiddenInputs' : 'hiddenOutputs';
    const expanded = state.expanded[expandedKey] || query.length > 0;

    if (items.length === 0) {
      list.append(el('div', 'wire-empty', side === 'input' ? '没有输入' : '没有输出'));
    }

    for (const item of shown) list.append(node(item, side));
    if (hidden.length > 0) {
      for (const item of expanded ? hidden : []) list.append(node(item, side));

      const toggle = el('button', 'tail-btn wire-tail');
      toggle.type = 'button';
      toggle.append(icon('chevron', expanded ? 'is-flipped' : ''));
      toggle.append(el('span', null, expanded ? '收起隐藏项' : `${hidden.length} 项已隐藏`));
      toggle.addEventListener('click', () => {
        state.expanded[expandedKey] = !expanded;
        viewCtx.update();
      });
      list.append(toggle);
    }

    root.append(list);
    return { root, list };
  }

  function node(item, side) {
    const card = el('div', 'node');
    card.dataset.kind = side;
    card.dataset.id = item.id;
    card.tabIndex = 0;
    card.setAttribute('role', 'button');
    if (item.disabled) card.classList.add('is-dimmed');
    if (!item.online) card.classList.add('is-offline');
    if (side === 'input' && state.pickedInputId === item.id) card.classList.add('is-picked');

    const head = el('div', 'node-head');
    if (side === 'input') {
      const swatch = el('span', 'node-color');
      swatch.style.background = inputColorOf(state, item.id);
      head.append(swatch);
    }

    head.append(icon(side === 'input' ? inputIcon(item.kind) : 'speaker', 'node-icon'));

    const name = el('span', 'node-name', displayName(item));
    head.append(name);

    if (side === 'output' && item.isDefault) {
      head.append(el('span', 'badge is-accent', '默认'));
    }

    if (!item.online) {
      head.append(el('span', 'badge is-warn', '未接入'));
    }

    const connected = snapshot.connections.some((connection) =>
      side === 'input' ? connection.inputId === item.id : connection.outputId === item.id);
    if (connected) head.append(el('span', 'node-dot', ''));

    head.append(iconButton(
      item.muted ? 'speaker-mute' : 'speaker',
      item.muted ? '取消静音' : '静音',
      () => {
        if (side === 'input') actions.patchInput(item.id, { muted: !item.muted });
        else actions.patchOutput(item.id, { muted: !item.muted });
      },
      item.muted ? 'node-tool is-alert' : 'node-tool'
    ));

    head.append(iconButton('gear', '设置', () => {
      if (side === 'input') actions.openInputDrawer(item.id);
      else actions.openOutputDrawer(item.id);
    }, 'node-tool'));

    const foot = el('div', 'node-foot');
    foot.append(createFader({
      gain: item.gain,
      level: item.level,
      enabled: true,
      meter: { kind: side === 'input' ? 'input' : 'output', id: item.id },
      onChange: (gain) => {
        if (side === 'input') actions.patchInput(item.id, { gain });
        else actions.patchOutput(item.id, { gain });
      }
    }));
    foot.addEventListener('click', (event) => event.stopPropagation());
    foot.addEventListener('mousedown', (event) => event.stopPropagation());

    card.append(head, foot);

    card.addEventListener('click', () => actions.pickNode(side, item.id));
    card.addEventListener('keydown', (event) => {
      if (event.key === 'Enter' || event.key === ' ') {
        event.preventDefault();
        actions.pickNode(side, item.id);
      }
    });

    return card;
  }
}

/* ---------------- 输入 / 输出 ---------------- */

export function endpointsView(ctx, kind) {
  const { state } = ctx;
  const isInput = kind === 'input';
  const searchKey = isInput ? 'inputs' : 'outputs';

  const toolbar = el('div', 'view-toolbar');

  if (isInput) {
    toolbar.append(segmented(
      [
        { value: 'all', label: '全部' },
        { value: 'app', label: '应用' },
        { value: 'mic', label: '麦克风' },
        { value: 'loopback', label: '扬声器监听' }
      ],
      state.inputFilter,
      (value) => {
        state.inputFilter = value;
        ctx.remount();
      }
    ));
  }

  toolbar.append(searchField(state.search[searchKey], isInput ? '搜索输入' : '搜索输出', (value) => {
    state.search[searchKey] = value;
    update();
  }));
  toolbar.append(sortButton(ctx, isInput ? 'input' : 'output'));
  toolbar.append(spacer());
  toolbar.append(iconButton('plus', '逐个选择添加', () =>
    (isInput ? ctx.actions.addInputDialog() : ctx.actions.addOutputDialog())));
  toolbar.append(textButton(`添加所有${isInput ? ADD_ALL_LABEL[state.inputFilter] : '输出'}`, {
    primary: true,
    onClick: () => (isInput ? ctx.actions.addAllInputs() : ctx.actions.addAllOutputs())
  }));

  const body = el('div', 'view-body');

  function update() {
    body.replaceChildren(...buildEndpointBody(ctx, kind));
  }

  update();
  return { el: viewShell(toolbar, body), update, dispose: () => {} };
}

function buildEndpointBody(ctx, kind) {
  const { state, actions } = ctx;
  const isInput = kind === 'input';
  const searchKey = isInput ? 'inputs' : 'outputs';
  const query = state.search[searchKey].trim().toLowerCase();
  const filter = isInput ? state.inputFilter : 'all';
  const allItems = isInput ? state.snapshot.inputs : state.snapshot.outputs;
  const items = filter === 'all'
    ? allItems
    : allItems.filter((item) => item.kind === FILTER_KIND[filter]);
  const filtered = sortEntries(
    state,
    items.filter((item) => matches(`${displayName(item)} ${item.name}`, query)),
    isInput ? 'input' : 'output'
  );

  if (filtered.length === 0) {
    const addAllLabel = `添加所有${isInput ? ADD_ALL_LABEL[filter] : '输出'}`;
    return [emptyState(
      isInput ? 'mic' : 'speaker',
      items.length === 0
        ? (filter === 'all'
          ? (isInput ? '还没有输入' : '还没有输出')
          : `还没有${ADD_ALL_LABEL[filter]}`)
        : '没有匹配的条目',
      items.length === 0
        ? [textButton(addAllLabel, {
          primary: true,
          onClick: () => (isInput ? actions.addAllInputs() : actions.addAllOutputs())
        })]
        : [textButton('清除搜索', {
          onClick: () => {
            state.search[searchKey] = '';
            ctx.remount();
          }
        })]
    )];
  }

  const panel = el('div', 'panel list');
  const shown = filtered.filter((item) => !item.hidden);
  const hidden = filtered.filter((item) => item.hidden);
  const expandedKey = isInput ? 'hiddenInputs' : 'hiddenOutputs';
  const expanded = state.expanded[expandedKey];

  for (const item of shown) panel.append(endpointRow(item, kind, ctx));

  if (hidden.length > 0) {
    const toggle = el('button', 'tail-btn list-tail');
    toggle.type = 'button';
    toggle.append(icon('chevron', expanded ? 'is-flipped' : ''));
    toggle.append(el('span', null, expanded ? '收起隐藏项' : `${hidden.length} 项已隐藏`));
    toggle.addEventListener('click', () => {
      state.expanded[expandedKey] = !expanded;
      ctx.update();
    });
    panel.append(toggle);

    if (expanded) {
      for (const item of hidden) panel.append(endpointRow(item, kind, ctx));
    }
  }

  return [panel];
}

function endpointRow(item, kind, ctx) {
  const { actions } = ctx;
  const isInput = kind === 'input';

  const row = el('div', 'item');
  if (item.disabled) row.classList.add('is-dimmed');
  if (!item.online) row.classList.add('is-offline');

  row.append(icon(isInput ? inputIcon(item.kind) : 'speaker', 'item-icon'));

  const main = el('div', 'item-main');
  const title = el('button', 'item-title', displayName(item));
  title.type = 'button';
  if (item.alias) {
    title.dataset.tip = item.name;
  } else if (isInput && item.processPath) {
    title.dataset.tip = item.processPath;
  } else if (!item.online) {
    title.dataset.tip = '来源未接入';
  }
  title.addEventListener('click', () => {
    if (isInput) actions.openInputDrawer(item.id);
    else actions.openOutputDrawer(item.id);
  });
  main.append(title);

  row.append(main);

  row.append(badgesFor(item, kind));
  row.append(gainControl(item, kind, ctx));
  row.append(muteButton(item, () => {
    if (isInput) actions.patchInput(item.id, { muted: !item.muted });
    else actions.patchOutput(item.id, { muted: !item.muted });
  }));

  // 输出设备上的「监听」开关：开一个同名监听输入（deviceLoopback），关就删掉它。
  if (!isInput) {
    const monitored = ctx.state.snapshot.inputs.some(
      (input) => input.kind === 'deviceLoopback' && input.deviceId === item.deviceId
    );
    row.append(iconButton(
      'headphone',
      monitored ? '关闭监听' : '监听该设备',
      () => actions.toggleMonitor(item),
      monitored ? 'is-on' : ''
    ));
  }

  row.append(iconButton('gear', '设置', () => {
    if (isInput) actions.openInputDrawer(item.id);
    else actions.openOutputDrawer(item.id);
  }));

  row.append(iconButton('more', '更多操作', (event) => {
    const patch = (changes) => {
      if (isInput) actions.patchInput(item.id, changes);
      else actions.patchOutput(item.id, changes);
    };

    showMenu(event.currentTarget, [
      {
        icon: 'pen',
        label: '重命名',
        onSelect: () => (isInput ? actions.openInputDrawer(item.id, true) : actions.openOutputDrawer(item.id, true))
      },
      {
        icon: item.disabled ? 'check' : 'ban',
        label: item.disabled ? '启用' : '禁用',
        onSelect: () => patch({ disabled: !item.disabled })
      },
      {
        icon: item.hidden ? 'eye' : 'eye-off',
        label: item.hidden ? '取消隐藏' : '隐藏',
        onSelect: () => patch({ hidden: !item.hidden })
      },
      {
        icon: 'trash',
        label: '删除',
        danger: true,
        onSelect: () => actions.removeEndpoint(kind, item)
      }
    ]);
  }));

  return row;
}

/* ---------------- 连接 ---------------- */

export function connectionsView(ctx) {
  const { state } = ctx;

  const toolbar = el('div', 'view-toolbar');
  toolbar.append(searchField(state.search.connections, '搜索连接', (value) => {
    state.search.connections = value;
    update();
  }));
  toolbar.append(sortButton(ctx, 'connection'));
  toolbar.append(spacer());
  toolbar.append(textButton('新建连接', {
    icon: 'plus',
    primary: true,
    onClick: () => ctx.actions.addConnectionDialog()
  }));

  const body = el('div', 'view-body');

  function update() {
    body.replaceChildren(...buildConnectionBody(ctx));
  }

  update();
  return { el: viewShell(toolbar, body), update, dispose: () => {} };
}

function buildConnectionBody(ctx) {
  const { state, actions } = ctx;
  const query = state.search.connections.trim().toLowerCase();
  const inputs = new Map(state.snapshot.inputs.map((item) => [item.id, item]));
  const outputs = new Map(state.snapshot.outputs.map((item) => [item.id, item]));

  const rows = sortConnections(state, state.snapshot.connections
    .map((connection) => ({
      connection,
      input: inputs.get(connection.inputId),
      output: outputs.get(connection.outputId)
    }))
    .filter((row) => row.input && row.output)
    .filter((row) => {
      if (!query) return true;
      return matches(`${displayName(row.input)} ${displayName(row.output)}`, query);
    }));

  if (rows.length === 0) {
    return [emptyState(
      'link',
      state.snapshot.connections.length === 0 ? '还没有连接' : '没有匹配的连接',
      state.snapshot.connections.length === 0
        ? [textButton('新建连接', { icon: 'plus', primary: true, onClick: () => actions.addConnectionDialog() })]
        : [textButton('清除搜索', {
          onClick: () => {
            state.search.connections = '';
            ctx.remount();
          }
        })]
    )];
  }

  const panel = el('div', 'panel list');
  for (const row of rows) {
    const item = el('div', 'item');
    if (row.connection.muted) item.classList.add('is-dimmed');

    item.append(icon('link', 'item-icon'));

    const main = el('div', 'item-main connection-main');
    const openDrawer = () => actions.openConnectionDrawer(row.connection.inputId, row.connection.outputId);

    const inputName = el('button', 'item-title', displayName(row.input));
    inputName.type = 'button';
    inputName.addEventListener('click', openDrawer);

    const outputName = el('button', 'item-title', displayName(row.output));
    outputName.type = 'button';
    outputName.addEventListener('click', openDrawer);

    main.append(inputName, icon('arrow-right', 'conn-arrow'), outputName);
    item.append(main);

    if (row.connection.muted) item.append(el('span', 'badge', '静音'));

    item.append(gainControlConnection(row.connection, ctx));

    item.append(iconButton(
      row.connection.muted ? 'speaker-mute' : 'speaker',
      row.connection.muted ? '取消静音' : '静音',
      () => actions.patchConnection(row.connection.inputId, row.connection.outputId, { muted: !row.connection.muted })
    ));

    item.append(iconButton('gear', '连接设置', () => actions.openConnectionDrawer(
      row.connection.inputId,
      row.connection.outputId
    )));

    item.append(iconButton('trash', '删除连接', () => actions.removeConnection(
      row.connection.inputId,
      row.connection.outputId
    )));

    panel.append(item);
  }

  return [panel];
}

function gainControlConnection(connection, ctx) {
  return createGainSlider({
    gain: connection.gain,
    onChange: (gain) => ctx.actions.patchConnection(connection.inputId, connection.outputId, { gain })
  });
}

/* ---------------- 设置 ---------------- */

const PLUGIN_STATUS = {
  active: { label: '运行中', tone: 'is-ok' },
  degraded: { label: '降级', tone: 'is-warn' },
  disabled: { label: '已停用', tone: 'is-muted' },
  error: { label: '错误', tone: 'is-error' }
};

const PLUGIN_KIND = { device: '设备', processing: '处理' };

export function settingsView(ctx) {
  const { state } = ctx;
  const body = el('div', 'view-body');

  /* ---------- 路由 ---------- */

  const routingPanel = el('section', 'panel');
  const routingHead = el('div', 'panel-head');
  routingHead.append(el('span', null, '路由'));
  const routingBody = el('div', 'settings-body');
  routingPanel.append(routingHead, routingBody);

  /* ---------- 插件 ---------- */

  const pluginPanel = el('section', 'panel');
  const pluginHead = el('div', 'panel-head');
  pluginHead.append(el('span', null, '插件'));
  const pluginList = el('div', 'plugin-list');
  const pluginNote = el('div', 'section-note', '停用插件不影响声音：仍可在输入/输出里直接选择该设备的扬声器/麦克风。');
  pluginPanel.append(pluginHead, pluginList, pluginNote);

  /* ---------- 外观 ---------- */

  const lookPanel = el('section', 'panel');
  const lookHead = el('div', 'panel-head');
  lookHead.append(el('span', null, '外观'));
  const lookBody = el('div', 'settings-body');
  lookBody.append(switchRow(
    '浅色模式',
    state.theme === 'light',
    (next) => ctx.actions.setTheme(next ? 'light' : 'dark'),
    '界面与窗口标题栏一起切换明暗'
  ));
  lookPanel.append(lookHead, lookBody);

  /* ---------- 系统 ---------- */

  const infoPanel = el('section', 'panel');
  const infoHead = el('div', 'panel-head');
  infoHead.append(el('span', null, '系统'));
  infoPanel.append(infoHead);

  const rows = [
    ['引擎版本', state.version || '—'],
    ['协议版本', state.protocol ? String(state.protocol) : '—'],
    ['配置目录', state.paths?.root || '—'],
    ['配置文件', state.paths?.config || '—'],
    ['日志文件', state.paths?.log || '—']
  ];

  for (const [label, value] of rows) {
    const row = el('div', 'kv');
    row.append(el('span', 'kv-key', label));
    const valueNode = el('span', 'kv-value', value);
    valueNode.dataset.tip = value;
    row.append(valueNode);
    infoPanel.append(row);
  }

  const foot = el('div', 'panel-foot');
  const reset = textButton('重置所有配置', { icon: 'trash', onClick: () => ctx.actions.resetAll() });
  reset.classList.add('is-danger');
  foot.append(reset);
  foot.append(textButton('查看日志', { icon: 'pulse', onClick: () => ctx.actions.showLogs() }));
  infoPanel.append(foot);

  body.append(routingPanel, lookPanel, pluginPanel, infoPanel);

  function renderRouting() {
    routingBody.replaceChildren();
    const settings = state.settings;

    if (!settings) {
      routingBody.append(el('div', 'panel-empty', '正在读取设置…'));
      return;
    }

    routingBody.append(switchRow(
      '锁定系统默认播放设备',
      Boolean(settings.lockDefaultOutput),
      (next) => ctx.actions.setSetting({ lockDefaultOutput: next }),
      '插拔耳机等设备变化时，系统默认播放设备保持不变'
    ));
    routingBody.append(switchRow(
      '锁定系统默认录音设备',
      Boolean(settings.lockDefaultInput),
      (next) => ctx.actions.setSetting({ lockDefaultInput: next }),
      '插拔设备时系统默认录音设备保持不变'
    ));
    routingBody.append(switchRow(
      '新软件自动接到默认输出',
      Boolean(settings.autoAttachApps),
      (next) => ctx.actions.setSetting({ autoAttachApps: next }),
      '仅对应用生效：新应用开始发声时自动加成输入并接到默认输出，不修改硬件设备'
    ));
    routingBody.append(switchRow(
      '自动添加新的输入和输出',
      Boolean(settings.autoAddEndpoints),
      (next) => ctx.actions.setSetting({ autoAddEndpoints: next }),
      '新应用、新插入的麦克风与扬声器自动加入列表，不自动建立连接'
    ));

    const block = el('div', 'default-outputs');
    block.append(el('div', 'field-label', '默认输出设备'));

    const list = el('div', 'device-picks');
    const devices = state.devices.render ?? [];
    const selected = new Set(settings.defaultOutputIds ?? []);
    // 「系统默认」优先看实时快照：宿主在默认设备变化时会推新拓扑，
    // 这里的端点清单是打开设置页时取的，可能已经过期。
    const liveDefault = new Set(
      (state.snapshot.outputs ?? []).filter((item) => item.isDefault).map((item) => item.deviceId)
    );
    const isSystemDefault = (device) =>
      liveDefault.size > 0 ? liveDefault.has(device.id) : Boolean(device.isDefault);

    if (devices.length === 0) {
      list.append(el('div', 'panel-empty', '未检测到播放设备'));
    }

    for (const device of devices) {
      const row = el('label', 'device-pick');
      const input = el('input');
      input.type = 'checkbox';
      input.checked = isSystemDefault(device) || selected.has(device.id);
      input.disabled = isSystemDefault(device);
      input.addEventListener('change', () => {
        const ids = devices
          .filter((item) => isSystemDefault(item) || (item.id === device.id ? input.checked : selected.has(item.id)))
          .map((item) => item.id);
        ctx.actions.setSetting({ defaultOutputIds: ids });
      });

      row.append(input, el('span', 'device-pick-name', device.name));
      if (isSystemDefault(device)) row.append(el('span', 'badge is-accent', '系统默认'));
      list.append(row);
    }

    block.append(list);
    routingBody.append(block);
  }

  function renderPlugins() {
    pluginList.replaceChildren();

    if (state.plugins === null) {
      pluginList.append(el('div', 'panel-empty', '正在读取插件…'));
      return;
    }

    if (state.plugins.length === 0) {
      pluginList.append(el('div', 'panel-empty', '未发现插件'));
      return;
    }

    for (const plugin of state.plugins) {
      pluginList.append(pluginRow(ctx, plugin));
    }
  }

  renderRouting();
  renderPlugins();

  return {
    el: viewShell(null, body),
    update: () => {
      renderRouting();
      renderPlugins();
    }
  };
}

function pluginRow(ctx, plugin) {
  const row = el('div', 'plugin-row');
  if (!plugin.enabled) row.classList.add('is-dimmed');

  const main = el('div', 'plugin-main');
  const line = el('div', 'plugin-line');
  line.append(el('span', 'plugin-name', plugin.name || plugin.id));
  line.append(el('span', 'badge', plugin.version ? `v${plugin.version}` : '—'));
  line.append(el('span', 'badge', PLUGIN_KIND[plugin.kind] ?? plugin.kind));

  const meta = PLUGIN_STATUS[plugin.status] ?? { label: plugin.status ?? '未知', tone: '' };
  line.append(el('span', `badge ${meta.tone}`, meta.label));
  main.append(line);

  const message = plugin.error?.trim() ||
    (plugin.status === 'degraded' ? '控制口不可用，仅使用音频端点' : '');
  if (message) main.append(el('div', 'plugin-error', message));
  row.append(main);

  const toggle = el('label', 'switch-row plugin-switch');
  const input = el('input');
  input.type = 'checkbox';
  input.checked = Boolean(plugin.enabled);
  input.dataset.tip = plugin.enabled ? '停用插件' : '启用插件';
  input.addEventListener('change', () => {
    input.disabled = true;
    ctx.actions.setPlugin(plugin.id, input.checked);
  });
  const track = el('span', 'switch');
  track.append(el('span', 'switch-knob'));
  toggle.append(input, track);
  row.append(toggle);

  return row;
}
