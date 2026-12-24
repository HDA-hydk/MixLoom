// MixLoom Next — 前端入口。只通过消息协议与宿主通信，不感知任何 C# 类型。
// 没有 WebView2 宿主时（例如用浏览器直接打开本页）自动进入 mock 模式，便于单独调界面。

import {
  initTooltip,
  el,
  icon,
  iconButton,
  textButton,
  switchRow,
  showModal,
  showConfirm,
  showDrawer,
  closeDrawer,
  showMenu,
  markDragging,
  liveCommit
} from './ui.js';
import { overviewView, endpointsView, connectionsView, settingsView, applyMeters } from './views.js';

const KIND_TEXT = {
  microphone: '麦克风',
  appTakeover: '应用',
  deviceLoopback: '设备回环'
};

const THEME_KEY = 'mixloom.theme';

function readTheme() {
  try {
    return localStorage.getItem(THEME_KEY) === 'light' ? 'light' : 'dark';
  } catch {
    return 'dark';
  }
}

const state = {
  page: 'overview',
  theme: readTheme(),
  overviewMode: 'matrix',
  version: '',
  protocol: 0,
  snapshot: { version: 0, inputs: [], outputs: [], connections: [] },
  devices: { render: [], capture: [] },
  apps: [],
  paths: null,
  search: { overview: '', inputs: '', outputs: '', connections: '' },
  inputFilter: 'all',
  onlyConnected: false,
  showOffline: false,
  sort: { input: 'name', output: 'name', connection: 'name' },
  pinWires: false,
  settings: null,
  plugins: null,
  processors: null,
  notified: { plugins: {} },
  expanded: {
    matrixRows: false,
    matrixCols: false,
    hiddenInputs: false,
    hiddenOutputs: false
  },
  pickedInputId: null
};

// 渲染前先把主题落到 DOM，避免先画深色再切浅色。
document.documentElement.dataset.theme = state.theme;

const pageTitles = {
  overview: '总览',
  inputs: '输入',
  outputs: '输出',
  connections: '连接',
  settings: '设置'
};

const els = {
  nav: document.getElementById('nav'),
  title: document.getElementById('page-title'),
  content: document.getElementById('content'),
  statusDot: document.getElementById('status-dot'),
  statusText: document.getElementById('status-text'),
  countInputs: document.querySelector('#count-inputs .num'),
  countOutputs: document.querySelector('#count-outputs .num'),
  countIssues: document.querySelector('#count-issues .num'),
  refresh: document.getElementById('btn-refresh'),
  log: document.getElementById('btn-log'),
  stopAll: document.getElementById('btn-stop-all')
};

const host = createHost();
let currentView = null;
let drawerTarget = null;

reportClient('info', '页面脚本已执行');

const app = {
  state,
  actions: null,
  update: () => refresh(),
  remount: () => navigate(state.page),
  perf: (level, message) => reportClient(level, message)
};

/* ---------------- 与宿主的通信 ---------------- */

function createHost() {
  const webview = window.chrome?.webview;
  const pending = new Map();
  let sequence = 0;

  if (webview) {
    webview.addEventListener('message', (event) => {
      const message = event.data;
      if (message && typeof message === 'object') {
        handleMessage(message);
      }
    });
  }

  function handleMessage(message) {
    switch (message.type) {
      case 'commandResult': {
        const entry = pending.get(message.id);
        if (!entry) return;
        pending.delete(message.id);
        clearTimeout(entry.timer);
        if (message.ok) {
          entry.resolve(message.data);
        } else {
          entry.reject(new Error(message.message || '命令失败'));
        }
        break;
      }
      case 'status':
        setStatus(message.payload?.level ?? 'info', message.payload?.message ?? '');
        break;
      case 'topology':
        applySnapshot(message.payload);
        break;
      case 'meters':
        applyMeters(message.payload);
        break;
      case 'ready':
        state.protocol = message.payload?.protocol ?? 0;
        state.version = message.payload?.version ?? state.version;
        break;
      default:
        break;
    }
  }

  function request(name, args) {
    if (!webview) {
      return mockRequest(name, args);
    }

    const id = `req-${++sequence}`;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        pending.delete(id);
        reject(new Error(`宿主未响应命令 ${name}`));
      }, 20000);

      pending.set(id, { resolve, reject, timer });
      webview.postMessage({ type: 'command', id, name, args: args ?? {} });
    });
  }

  return { request, isMock: !webview };
}

/* ---------------- 浏览器预览用的假引擎 ---------------- */

const mock = {
  devices: {
    render: [
      { id: 'mock-r1', name: '扬声器 (Realtek USB Audio)', flow: 'render', isDefault: true },
      { id: 'mock-r2', name: 'CABLE Input (VB-Audio Virtual Cable)', flow: 'render', isDefault: false },
      { id: 'mock-r3', name: 'Voicemeeter In 1 (VB-Audio Voicemeeter VAIO)', flow: 'render', isDefault: false },
      { id: 'mock-r4', name: '数字音频 (HDMI)', flow: 'render', isDefault: false }
    ],
    capture: [
      { id: 'mock-c1', name: '麦克风阵列 (Intel Smart Sound)', flow: 'capture', isDefault: true },
      { id: 'mock-c2', name: 'CABLE Output (VB-Audio Virtual Cable)', flow: 'capture', isDefault: false }
    ]
  },
  apps: [
    { processPath: 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe', name: 'Google Chrome', isPlaying: true },
    { processPath: 'D:\\Music\\foobar2000\\foobar2000.exe', name: 'foobar2000', isPlaying: true }
  ],
  snapshot: {
    version: 1,
    inputs: [],
    outputs: [],
    connections: []
  },
  settings: {
    relayDeviceId: null,
    lockDefaultOutput: false,
    lockDefaultInput: false,
    autoAttachApps: false,
    autoAddEndpoints: false,
    defaultOutputIds: []
  },
  sequence: 0
};

function mockInput(kind, name, deviceId, processPath) {
  return {
    id: `in-mock${++mock.sequence}`,
    kind,
    name,
    alias: null,
    detail: processPath,
    deviceId,
    processPath,
    gain: 1,
    muted: false,
    disabled: false,
    hidden: false,
    online: true,
    state: 'stopped',
    error: null,
    level: 0,
    capturedFrames: 0,
    relayDeviceId: null
  };
}

function mockOutput(deviceId, name, isDefault) {
  return {
    id: `out-mock${++mock.sequence}`,
    deviceId,
    name,
    alias: null,
    gain: 1,
    muted: false,
    disabled: false,
    hidden: false,
    exclusive: false,
    online: true,
    isDefault,
    state: 'stopped',
    error: null,
    level: 0,
    bufferedMilliseconds: 0,
    droppedFrames: 0,
    underrunFrames: 0,
    clippedSamples: 0
  };
}

async function mockRequest(name, args) {
  await new Promise((resolve) => setTimeout(resolve, 30));
  const snapshot = mock.snapshot;
  const bump = () => {
    snapshot.version += 1;
    return snapshot;
  };

  switch (name) {
    case 'ping':
      return { serverTime: new Date().toISOString(), version: 'mock' };
    case 'paths':
      return {
        root: '%LOCALAPPDATA%\\MixLoom.Next',
        config: '%LOCALAPPDATA%\\MixLoom.Next\\graph.json',
        log: '%LOCALAPPDATA%\\MixLoom.Next\\logs\\host.jsonl'
      };
    case 'snapshot':
    case 'scan':
      return bump();
    case 'devices':
      return mock.devices[args?.flow === 'capture' ? 'capture' : 'render'];
    case 'listApps':
      return mock.apps;
    case 'addInput': {
      const kind = args.kind === 'app' ? 'appTakeover' : args.kind === 'loopback' ? 'deviceLoopback' : 'microphone';
      if (kind === 'appTakeover') {
        const name = mock.apps.find((item) => item.processPath === args.processPath)?.name ?? '应用';
        snapshot.inputs.push(mockInput(kind, name, null, args.processPath));
      } else {
        const pool = kind === 'microphone' ? mock.devices.capture : mock.devices.render;
        const name = pool.find((item) => item.id === args.deviceId)?.name ?? '设备';
        snapshot.inputs.push(mockInput(kind, name, args.deviceId, null));
      }
      return bump();
    }
    case 'addAllInputs': {
      const kind = args.kind ?? 'all';
      const exists = (item) => snapshot.inputs.some((existing) => existing.kind === item.kind &&
        (item.kind === 'appTakeover' ? existing.processPath === item.processPath : existing.deviceId === item.deviceId));
      const push = (item) => {
        if (!exists(item)) snapshot.inputs.push(item);
      };

      if (kind === 'all' || kind === 'mic') {
        for (const device of mock.devices.capture) push(mockInput('microphone', device.name, device.id, null));
      }
      if (kind === 'all' || kind === 'loopback') {
        for (const device of mock.devices.render) push(mockInput('deviceLoopback', device.name, device.id, null));
      }
      if (kind === 'all' || kind === 'app') {
        for (const app of mock.apps) push(mockInput('appTakeover', app.name, null, app.processPath));
      }
      return bump();
    }
    case 'addOutput': {
      const device = mock.devices.render.find((item) => item.id === args.deviceId);
      snapshot.outputs.push(mockOutput(args.deviceId, device?.name ?? '设备', Boolean(device?.isDefault)));
      return bump();
    }
    case 'addAllOutputs': {
      for (const device of mock.devices.render) {
        if (snapshot.outputs.some((item) => item.deviceId === device.id)) continue;
        snapshot.outputs.push(mockOutput(device.id, device.name, Boolean(device.isDefault)));
      }
      return bump();
    }
    case 'removeInput':
      snapshot.inputs = snapshot.inputs.filter((item) => item.id !== args.inputId);
      snapshot.connections = snapshot.connections.filter((item) => item.inputId !== args.inputId);
      return bump();
    case 'removeOutput':
      snapshot.outputs = snapshot.outputs.filter((item) => item.id !== args.outputId);
      snapshot.connections = snapshot.connections.filter((item) => item.outputId !== args.outputId);
      return bump();
    case 'updateInput': {
      const input = snapshot.inputs.find((item) => item.id === args.inputId);
      if (input) Object.assign(input, patchOf(args));
      return bump();
    }
    case 'updateOutput': {
      const output = snapshot.outputs.find((item) => item.id === args.outputId);
      if (output) Object.assign(output, patchOf(args));
      return bump();
    }
    case 'connect':
      if (!snapshot.connections.some((item) => item.inputId === args.inputId && item.outputId === args.outputId)) {
        snapshot.connections.push({
          inputId: args.inputId,
          outputId: args.outputId,
          gain: 1,
          muted: false,
          state: 'idle',
          level: 0,
          bufferedMilliseconds: 0,
          droppedFrames: 0,
          underrunFrames: 0,
          processorCount: 0
        });
      }
      return bump();
    case 'disconnect':
      snapshot.connections = snapshot.connections.filter((item) =>
        !(item.inputId === args.inputId && item.outputId === args.outputId));
      return bump();
    case 'stopAll':
      snapshot.connections = [];
      return bump();
    case 'resetConfig':
      snapshot.inputs = [];
      snapshot.outputs = [];
      snapshot.connections = [];
      mock.settings = {
        relayDeviceId: null,
        lockDefaultOutput: false,
        lockDefaultInput: false,
        autoAttachApps: false,
        autoAddEndpoints: false,
        defaultOutputIds: []
      };
      return bump();
    case 'processors':
      return {
        items: [
          {
            kind: 'eq',
            name: '均衡器',
            countParam: 'bands',
            parameters: [
              {
                name: 'layout', label: '频段方式', unit: '', min: 0, max: 1, step: 1, default: 0,
                choices: ['对数等分', '倍频程']
              },
              { name: 'bands', label: '段数', unit: '段', min: 1, max: 12, step: 1, default: 3 },
              { name: 'band1', label: '第 1 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band2', label: '第 2 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band3', label: '第 3 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band4', label: '第 4 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band5', label: '第 5 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band6', label: '第 6 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band7', label: '第 7 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band8', label: '第 8 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band9', label: '第 9 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band10', label: '第 10 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band11', label: '第 11 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 },
              { name: 'band12', label: '第 12 段', unit: 'dB', min: -12, max: 12, step: 0.5, default: 0 }
            ]
          },
          { kind: 'passthrough', name: '直通', parameters: [] }
        ]
      };
    case 'addProcessor':
    case 'updateProcessor':
    case 'removeProcessor':
    case 'moveProcessor':
      return bump();
    case 'settings':
      return mock.settings;
    case 'updateSettings':
      Object.assign(mock.settings, args ?? {});
      return mock.settings;
    case 'setTheme':
      return true;
    case 'updateConnection': {
      const connection = snapshot.connections.find((item) =>
        item.inputId === args.inputId && item.outputId === args.outputId);
      if (connection) Object.assign(connection, patchOf(args));
      return bump();
    }
    case 'log':
      return [
        { time: new Date().toISOString(), level: 'info', area: 'mock', message: '浏览器预览模式，数据全部来自假引擎。' }
      ];
    default:
      throw new Error(`未知命令：${name}`);
  }
}

function patchOf(args) {
  const patch = {};
  for (const key of ['alias', 'gain', 'muted', 'disabled', 'hidden', 'exclusive']) {
    if (Object.prototype.hasOwnProperty.call(args, key)) patch[key] = args[key];
  }
  return patch;
}

/* ---------------- 命令与动作 ---------------- */

async function mutate(name, args) {
  try {
    const snapshot = await host.request(name, args);
    applySnapshot(snapshot);
    return true;
  } catch (error) {
    setStatus('error', error.message);
    return false;
  }
}

const actions = {
  patchInput(id, patch) {
    return mutate('updateInput', { inputId: id, ...patch });
  },
  patchOutput(id, patch) {
    return mutate('updateOutput', { outputId: id, ...patch });
  },
  patchConnection(inputId, outputId, patch) {
    return mutate('updateConnection', { inputId, outputId, ...patch });
  },
  toggleConnection(inputId, outputId) {
    const connected = state.snapshot.connections.some((item) =>
      item.inputId === inputId && item.outputId === outputId);
    return mutate(connected ? 'disconnect' : 'connect', { inputId, outputId });
  },
  openInputDrawer(id, focusAlias = false) {
    drawerTarget = { type: 'input', id };
    renderDrawer(focusAlias);
  },
  openOutputDrawer(id, focusAlias = false) {
    drawerTarget = { type: 'output', id };
    renderDrawer(focusAlias);
  },
  openConnectionDrawer(inputId, outputId) {
    drawerTarget = { type: 'connection', inputId, outputId };
    renderDrawer(false);
  },
  addInputDialog() {
    return openAddInputDialog();
  },
  addAllInputs() {
    return runAddAllInputs();
  },
  addAllOutputs() {
    return runAddAllOutputs();
  },
  addOutputDialog() {
    return openAddOutputDialog();
  },
  addConnectionDialog() {
    return openAddConnectionDialog();
  },
  setPlugin(id, enabled) {
    return runSetPlugin(id, enabled);
  },
  setSetting(patch) {
    return runSetting(patch);
  },
  setTheme(theme) {
    return runSetTheme(theme);
  },
  resetAll() {
    return resetAllConfig();
  },
  addProcessor(target, kind) {
    return runProcessorCommand('addProcessor', { ...target, kind });
  },
  updateProcessor(target, processorId, patch) {
    return runProcessorCommand('updateProcessor', { ...target, processorId, ...patch });
  },
  removeProcessor(target, processorId) {
    return runProcessorCommand('removeProcessor', { ...target, processorId });
  },
  moveProcessor(target, processorId, index) {
    return runProcessorCommand('moveProcessor', { ...target, processorId, index });
  },
  pickNode(side, id) {
    if (side === 'input') {
      state.pickedInputId = state.pickedInputId === id ? null : id;
      refresh();
      return;
    }

    if (!state.pickedInputId) {
      setStatus('warn', '先点左侧输入，再点右侧输出');
      return;
    }

    actions.toggleConnection(state.pickedInputId, id);
  },
  /** 输出设备的「监听」开关：开 = 建一个同名监听输入（deviceLoopback），关 = 删掉它。 */
  async toggleMonitor(item) {
    const existing = state.snapshot.inputs.find(
      (input) => input.kind === 'deviceLoopback' && input.deviceId === item.deviceId
    );
    if (existing) {
      await mutate('removeInput', { inputId: existing.id });
      return;
    }

    await mutate('addInput', { kind: 'loopback', deviceId: item.deviceId });
  },
  async removeEndpoint(kind, item) {
    const isInput = kind === 'input';
    const ok = await showConfirm({
      title: isInput ? '删除输入' : '删除输出',
      message: `「${displayName(item)}」以及它的全部连接会被删除，此操作无法撤销。`,
      confirmLabel: '删除',
      danger: true
    });
    if (!ok) return;
    await mutate(isInput ? 'removeInput' : 'removeOutput', isInput ? { inputId: item.id } : { outputId: item.id });
  },
  async removeConnection(inputId, outputId) {
    const ok = await showConfirm({
      title: '删除连接',
      message: '删除后这条通路的音量与静音设置会一起移除。',
      confirmLabel: '删除',
      danger: true
    });
    if (!ok) return;
    await mutate('disconnect', { inputId, outputId });
  },
  showLogs() {
    return openLogDialog();
  }
};

app.actions = actions;

async function runAddAllInputs() {
  const before = state.snapshot.inputs.length;
  if (!await mutate('addAllInputs', { kind: state.inputFilter })) return;
  const added = state.snapshot.inputs.length - before;
  setStatus(added > 0 ? 'ok' : 'warn', added > 0 ? `已添加 ${added} 个输入` : '没有新的可添加项');
}

async function runAddAllOutputs() {
  const before = state.snapshot.outputs.length;
  if (!await mutate('addAllOutputs', {})) return;
  const added = state.snapshot.outputs.length - before;
  setStatus(added > 0 ? 'ok' : 'warn', added > 0 ? `已添加 ${added} 个输出` : '没有新的可添加项');
}

/* ---------------- 启动与刷新 ---------------- */

// 页面里的异常在发布版没有控制台可看，统一写进宿主日志，出问题时有据可查。
window.addEventListener('error', (event) => {
  reportClient('error', `${event.message} (${event.filename}:${event.lineno}:${event.colno})`);
});

window.addEventListener('unhandledrejection', (event) => {
  const reason = event.reason;
  reportClient('error', reason?.stack ?? String(reason));
});

function reportClient(level, message) {
  try {
    host.request('clientLog', { level, message: String(message).slice(0, 2000) }).catch(() => {});
  } catch {
    // 日志本身失败不能再抛，否则掩盖原始错误。
  }
}

wireUi();
init();

function wireUi() {
  els.nav.addEventListener('click', (event) => {
    const button = event.target.closest('.nav-item');
    if (button) navigate(button.dataset.page);
  });

  els.refresh.addEventListener('click', () => rescan());
  els.log.addEventListener('click', () => openLogDialog());
  els.stopAll.addEventListener('click', async () => {
    if (await mutate('stopAll', {})) {
      setStatus('ok', '已断开全部连接，应用原输出已恢复');
    }
  });
}

async function init() {
  initTooltip();

  // 启动时把当前主题告诉宿主，让原生标题栏一开始就与页面一致。
  host.request('setTheme', { dark: state.theme === 'dark' }).catch(() => {});

  const cached = restoreCache();
  navigate('overview');
  setStatus('', cached ? '正在显示上次的配置…' : '正在连接引擎…');

  try {
    const info = await host.request('ping');
    state.version = info?.version ?? '';
    setStatus('ok', host.isMock ? '浏览器预览模式（假数据）' : '引擎已连接');
  } catch (error) {
    setStatus('error', `连接失败：${error.message}`);
  }

  await loadAll();
  loadProcessors();
}

async function runSetPlugin(id, enabled) {
  try {
    const data = await host.request('setPlugin', { id, enabled });
    state.plugins = data?.items ?? state.plugins;
    notePlugins(state.plugins);
    setStatus('ok', enabled ? '插件已启用' : '插件已停用');
  } catch (error) {
    setStatus('error', error.message);
  }

  refresh();

  // 插件状态由握手决定，刚返回的描述可能仍是旧值；端点也可能被重新注册。
  setTimeout(async () => {
    await loadPlugins();
    await refreshDevices();
  }, 800);
}

async function refreshDevices() {
  const results = await Promise.allSettled([
    fetchDevices('render'),
    fetchDevices('capture')
  ]);

  if (results[0].status === 'fulfilled') state.devices.render = results[0].value ?? [];
  if (results[1].status === 'fulfilled') state.devices.capture = results[1].value ?? [];
  refresh();
}

/** 端点枚举排在扫描后面，满载时可能超时，失败自动重试一次。 */
async function fetchDevices(flow) {
  try {
    return await host.request('devices', { flow });
  } catch (error) {
    await new Promise((resolve) => setTimeout(resolve, 500));
    return host.request('devices', { flow });
  }
}

/** 停全部路由、删光输入输出与处理链、设置回到默认值。 */
async function resetAllConfig() {
  const ok = await showConfirm({
    title: '重置所有配置',
    message: '将断开全部连接，删除所有输入、输出及其处理链，并把设置恢复为默认值。此操作不可撤销。',
    confirmLabel: '全部重置',
    danger: true
  });
  if (!ok) return;

  setStatus('', '正在重置配置…');

  try {
    const snapshot = await host.request('resetConfig');
    applySnapshot(snapshot);
    state.settings = null;
    await loadSettings();
    setStatus('ok', '已重置全部配置');
  } catch (error) {
    setStatus('error', `重置失败：${error.message}`);
  }
}

async function runSetting(patch) {
  try {
    const data = await host.request('updateSettings', patch);
    if (data) state.settings = { ...(state.settings ?? {}), ...data };
  } catch (error) {
    setStatus('error', error.message);
  }

  refresh();
}

/** 主题只影响界面与原生标题栏，不进配置文件，存在 localStorage。 */
function runSetTheme(theme) {
  const next = theme === 'light' ? 'light' : 'dark';
  state.theme = next;
  document.documentElement.dataset.theme = next;
  try {
    localStorage.setItem(THEME_KEY, next);
  } catch {
    // 存储不可用时只在本次会话内生效。
  }

  // 原生标题栏归宿主画，页面只能通过协议告知。
  host.request('setTheme', { dark: next === 'dark' }).catch(() => {});
  refresh();
}

async function loadSettings() {
  try {
    state.settings = await host.request('settings');
  } catch (error) {
    setStatus('error', error.message);
  }

  refresh();
}

async function loadPlugins() {  try {
    const data = await host.request('plugins');
    state.plugins = data?.items ?? [];
    notePlugins(state.plugins);
  } catch (error) {
    state.plugins = [];
    setStatus('error', error.message);
  }

  refresh();
}

/** 降级只在首次出现时提示一次，避免重复推送刷屏。 */
function notePlugins(items) {
  for (const plugin of items ?? []) {
    if (plugin.status === 'degraded') {
      if (state.notified.plugins[plugin.id]) continue;
      state.notified.plugins[plugin.id] = true;
      setStatus('warn', `${plugin.name}：${plugin.error || '插件降级，仅使用音频端点'}`);
    } else {
      delete state.notified.plugins[plugin.id];
    }
  }
}

/* ---------------- 本地缓存 ---------------- */

// 上一次的快照先画出来，等宿主回包后再增量修正，避免启动时白屏等待。
const CACHE_KEY = 'mixloom.cache.v1';
let cacheTimer = 0;

function restoreCache() {
  try {
    const cache = JSON.parse(localStorage.getItem(CACHE_KEY) ?? 'null');
    if (!cache?.snapshot?.inputs || !cache.snapshot.outputs) return false;

    state.snapshot = cache.snapshot;
    if (cache.devices) {
      state.devices = {
        render: cache.devices.render ?? [],
        capture: cache.devices.capture ?? []
      };
    }
    if (cache.settings) state.settings = cache.settings;
    restoredFromCache = true;
    return true;
  } catch {
    return false;
  }
}

function writeCache() {
  // 节流写入：忙的时候每 1.5 秒落一次，避免连续推送时反复序列化。
  if (cacheTimer) return;
  cacheTimer = setTimeout(flushCache, 1500);
}

function flushCache() {
  clearTimeout(cacheTimer);
  cacheTimer = 0;
  try {
    localStorage.setItem(CACHE_KEY, JSON.stringify({
      snapshot: state.snapshot,
      devices: state.devices,
      settings: state.settings
    }));
  } catch {
    // 配额不足或存储被禁用时放弃缓存，不影响主流程。
  }
}

window.addEventListener('pagehide', flushCache);

async function loadAll() {
  const results = await Promise.allSettled([
    host.request('scan'),
    fetchDevices('render'),
    fetchDevices('capture'),
    host.request('listApps'),
    host.request('paths')
  ]);

  if (results[0].status === 'fulfilled') applySnapshot(results[0].value);
  if (results[1].status === 'fulfilled') state.devices.render = results[1].value ?? [];
  if (results[2].status === 'fulfilled') state.devices.capture = results[2].value ?? [];
  if (results[3].status === 'fulfilled') state.apps = results[3].value ?? [];
  if (results[4].status === 'fulfilled') state.paths = results[4].value ?? null;

  const failure = results.find((result) => result.status === 'rejected');
  if (failure) {
    setStatus('error', failure.reason.message);
  }

  refresh();
  reportClient('info', `界面就绪：输入 ${state.snapshot.inputs.length}，输出 ${state.snapshot.outputs.length}，连接 ${state.snapshot.connections.length}`);
}

async function rescan() {
  setStatus('', '正在重新扫描…');
  try {
    const snapshot = await host.request('scan');
    applySnapshot(snapshot);

    const results = await Promise.allSettled([
      fetchDevices('render'),
      fetchDevices('capture'),
      host.request('listApps')
    ]);
    if (results[0].status === 'fulfilled') state.devices.render = results[0].value ?? [];
    if (results[1].status === 'fulfilled') state.devices.capture = results[1].value ?? [];
    if (results[2].status === 'fulfilled') state.apps = results[2].value ?? [];

    refresh();
    setStatus('ok', '已重新扫描');
  } catch (error) {
    setStatus('error', `扫描失败：${error.message}`);
  }
}

function applySnapshot(snapshot) {
  if (!snapshot) return;
  const previous = state.snapshot;
  state.snapshot = snapshot;
  // 从本地缓存恢复后，第一份真实快照即使版本号相同也要渲染一次。
  if (previous.version === snapshot.version && !restoredFromCache) return;
  restoredFromCache = false;
  scheduleRefresh();
}

let restoredFromCache = false;
let refreshFrame = 0;

/** 推送频繁时合并到下一帧，一帧最多渲染一次。 */
function scheduleRefresh() {
  if (refreshFrame) return;
  refreshFrame = requestAnimationFrame(() => {
    refreshFrame = 0;
    refresh();
  });
}

function refresh() {
  if (refreshFrame) {
    cancelAnimationFrame(refreshFrame);
    refreshFrame = 0;
  }

  // 拖动推子期间挂起重绘：矩阵只做补丁，但连线视图会重建节点，拖到一半会被换掉。
  if (document.documentElement.dataset.dragging === '1') {
    pendingRefresh = true;
    return;
  }

  pendingRefresh = false;

  // 分段容错：任何一段渲染出错都只上报，不让整页刷新停摆。
  try {
    updateCounters();
  } catch (error) {
    reportClient('error', `计数渲染失败：${error.message}`);
  }

  try {
    currentView?.update();
  } catch (error) {
    reportClient('error', `视图渲染失败：${error.message}`);
  }

  try {
    if (drawerTarget) renderDrawer(false);
  } catch (error) {
    reportClient('error', `抽屉渲染失败：${error.message}`);
  }

  writeCache();
}

let pendingRefresh = false;

window.addEventListener('mixloom:dragend', () => {
  // 松手后立刻重建会用到还没回包的旧增益，稍等一下让最后一次提交先落地。
  if (!pendingRefresh) return;
  setTimeout(() => {
    if (pendingRefresh) refresh();
  }, 150);
});
window.addEventListener('pointerup', () => markDragging(false));
window.addEventListener('pointercancel', () => markDragging(false));

function updateCounters() {
  const inputs = state.snapshot.inputs ?? [];
  const outputs = state.snapshot.outputs ?? [];
  els.countInputs.textContent = String(inputs.length);
  els.countOutputs.textContent = String(outputs.length);
  els.countIssues.textContent = String(
    [...inputs, ...outputs].filter((item) => !item.online || item.disabled).length
  );
}

function setStatus(level, message) {
  els.statusDot.className = 'status-dot';
  if (level === 'ok' || level === 'info') els.statusDot.classList.add('is-ok');
  if (level === 'warn') els.statusDot.classList.add('is-warn');
  if (level === 'error') els.statusDot.classList.add('is-error');
  els.statusText.textContent = message;
}

/* ---------------- 路由 ---------------- */

function navigate(page) {
  if (!pageTitles[page]) return;
  state.page = page;
  els.title.textContent = pageTitles[page];
  for (const item of els.nav.querySelectorAll('.nav-item')) {
    item.classList.toggle('is-active', item.dataset.page === page);
  }

  currentView?.dispose?.();
  els.content.replaceChildren();
  currentView = buildView();
  els.content.append(currentView.el);

  if (page === 'settings') ensureSettingsData();
}

function ensureSettingsData() {
  loadSettings();
  loadPlugins();
}

function buildView() {
  switch (state.page) {
    case 'inputs':
      return endpointsView(app, 'input');
    case 'outputs':
      return endpointsView(app, 'output');
    case 'connections':
      return connectionsView(app);
    case 'settings':
      return settingsView(app);
    default:
      return overviewView(app);
  }
}

/* ---------------- 工具 ---------------- */

function displayName(item) {
  return item.alias?.trim() || item.name;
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

function dbText(gain) {
  if (!(gain > 0.0005)) return '-∞';
  const db = gainToDb(gain);
  return `${db > 0 ? '+' : ''}${db.toFixed(1)} dB`;
}

/* ---------------- 抽屉 ---------------- */

function renderDrawer(focusAlias) {
  if (!drawerTarget) return;

  if (drawerTarget.type === 'input') {
    buildInputDrawer(focusAlias);
  } else if (drawerTarget.type === 'output') {
    buildOutputDrawer(focusAlias);
  } else {
    buildConnectionDrawer();
  }
}

function drawerGain(gain, onChange) {
  const field = el('div', 'field');
  const head = el('div', 'field-head');
  head.append(el('span', 'field-label', '音量'));
  const value = el('span', 'field-value num', dbText(gain));
  head.append(value);

  const slider = el('input', 'gain-slider is-wide');
  slider.type = 'range';
  slider.min = String(MIN_DB);
  slider.max = String(MAX_DB);
  slider.step = '0.5';
  slider.value = String(gainToDb(gain).toFixed(1));
  slider.dataset.tip = '双击复位到 0 dB';

  slider.addEventListener('pointerdown', () => markDragging(true));
  slider.addEventListener('input', () => {
    value.textContent = dbText(dbToGain(Number(slider.value)));
  });
  liveCommit(slider, (db) => onChange(dbToGain(db)));
  slider.addEventListener('dblclick', (event) => {
    event.preventDefault();
    slider.value = '0';
    value.textContent = dbText(1);
    onChange(1);
  });

  field.append(head, slider);
  return field;
}

function drawerAlias(item, onCommit) {
  const field = el('label', 'field');
  field.append(el('span', 'field-label', '备注'));

  const input = el('input', 'text-input');
  input.type = 'text';
  input.value = item.alias ?? '';
  input.placeholder = item.name;
  input.maxLength = 80;
  input.addEventListener('dblclick', () => {
    input.value = '';
  });
  input.addEventListener('keydown', (event) => {
    if (event.key === 'Enter') {
      event.preventDefault();
      input.blur();
    }
  });
  input.addEventListener('blur', () => {
    const value = input.value.trim();
    if (value === (item.alias ?? '')) return;
    onCommit(value);
  });

  field.append(input);
  return { field, input };
}

/* ---------------- 处理链 ---------------- */

async function loadProcessors() {
  try {
    const data = await host.request('processors');
    state.processors = data?.items ?? [];
  } catch (error) {
    state.processors = [];
    setStatus('error', `模块目录读取失败：${error.message}`);
    host.request('clientLog', { level: 'error', message: `processors 读取失败：${error.message}` }).catch(() => {});
  }

  refresh();
}

/** 只填目录、不刷新视图，供“添加”菜单按需取用。 */
async function ensureProcessorCatalog() {
  if (state.processors?.length) return state.processors;

  try {
    const data = await host.request('processors');
    state.processors = data?.items ?? [];
  } catch (error) {
    state.processors = [];
    setStatus('error', `模块目录读取失败：${error.message}`);
  }

  return state.processors;
}

async function runProcessorCommand(name, args) {
  try {
    const snapshot = await host.request(name, args);
    applySnapshot(snapshot);
    reportClient('info', `处理链 ${name} 完成：${processorCountOf(snapshot, args)} 个模块`);
  } catch (error) {
    reportClient('warn', `处理链 ${name} 失败：${error.message}`);
    setStatus('error', error.message);
    refresh();
  }
}

/** 处理链命令返回后记录该层当前的模块数，便于对照界面是否刷新。 */
function processorCountOf(snapshot, args) {
  if (!snapshot) return -1;

  if (args.inputId && args.outputId) {
    return snapshot.connections?.find((item) => item.inputId === args.inputId && item.outputId === args.outputId)
      ?.processors?.length ?? -1;
  }

  if (args.inputId) {
    return snapshot.inputs?.find((item) => item.id === args.inputId)?.processors?.length ?? -1;
  }

  if (args.outputId) {
    return snapshot.outputs?.find((item) => item.id === args.outputId)?.processors?.length ?? -1;
  }

  return -1;
}

function compactSwitch(checked, onChange) {
  const wrap = el('label', 'switch-row proc-switch');
  const input = el('input');
  input.type = 'checkbox';
  input.checked = checked;
  input.addEventListener('change', () => onChange(input.checked));

  const track = el('span', 'switch');
  track.append(el('span', 'switch-knob'));
  wrap.append(input, track);
  return wrap;
}

function formatParam(value, param) {
  const step = Number(param.step) || 0.01;
  const decimals = step >= 1 ? 0 : step >= 0.1 ? 1 : 2;
  const text = Number(value).toFixed(decimals);
  return param.unit ? `${text} ${param.unit}` : text;
}

function processorChain(target, items) {
  const section = el('section', 'proc-section');
  const head = el('div', 'field-head');
  head.append(el('span', 'field-label', '处理链'));
  head.append(textButton('添加', {
    icon: 'plus',
    onClick: async (event) => {
      // 不在这里 refresh，避免抽屉重建后菜单锚点被卸载。
      const anchor = event.currentTarget;
      const catalog = await ensureProcessorCatalog();
      if (!catalog.length) {
        setStatus('warn', '模块目录读取失败，请稍后重试');
        return;
      }

      showMenu(anchor, catalog.map((module) => ({
        label: module.name,
        onSelect: () => actions.addProcessor(target, module.kind)
      })));
    }
  }));
  section.append(head);

  if (!items?.length) {
    section.append(el('div', 'proc-empty', '这一层还没有处理模块'));
    return section;
  }

  const list = el('div', 'proc-list');
  items.forEach((item, index) => {
    list.append(processorCard(target, item, index, items.length));
  });
  section.append(list);
  return section;
}

function processorCard(target, item, index, total) {
  const card = el('div', 'proc');
  if (!item.enabled) card.classList.add('is-dimmed');

  const head = el('div', 'proc-head');

  const up = iconButton('chevron', '上移', index > 0
    ? () => actions.moveProcessor(target, item.id, index - 1)
    : null, 'proc-move is-up');
  if (index === 0) up.disabled = true;
  head.append(up);

  const down = iconButton('chevron', '下移', index < total - 1
    ? () => actions.moveProcessor(target, item.id, index + 1)
    : null, 'proc-move is-down');
  if (index === total - 1) down.disabled = true;
  head.append(down);

  head.append(el('span', 'proc-name', item.name || item.kind));
  head.append(compactSwitch(item.enabled, (next) =>
    actions.updateProcessor(target, item.id, { enabled: next })));
  head.append(iconButton('trash', '移除', () => actions.removeProcessor(target, item.id), 'proc-remove'));

  card.append(head);

  const module = (state.processors ?? []).find((entry) => entry.kind === item.kind);
  const params = module?.parameters ?? Object.keys(item.params ?? {}).map((name) => ({ name, label: name }));

  if (item.kind === 'loudness' && params.length) {
    card.append(el('div', 'proc-hint', '声音大了压、小了抬，最多提升 maxBoost；突变会立刻压下，静音不抬底噪'));
  }

  if (params.length) {
    const grid = el('div', 'proc-params');

    // 带序号的参数（例如 EQ 的各段）单独放一个容器：调段数时只重建这一块，
    // 不重建段数滑杆本身，拖动就不会被打断。
    const indexed = el('div', 'proc-params');
    const rebuildIndexed = () => {
      indexed.textContent = '';
      for (const param of params) {
        if (!paramIndex(param) || !paramActive(module, item, param)) continue;
        indexed.append(paramControl(target, item, module, param, rebuildIndexed));
      }
      if (!indexed.childElementCount) indexed.remove();
      else if (!indexed.parentNode) grid.append(indexed);
    };

    for (const param of params) {
      if (paramIndex(param)) continue;
      grid.append(paramControl(target, item, module, param, rebuildIndexed));
    }

    rebuildIndexed();
    if (grid.childElementCount) card.append(grid);
  }

  return card;
}

/** 参数名以数字结尾的项是「带序号的一份」（例如 band3），返回序号，否则返回 0。 */
function paramIndex(param) {
  const match = /(\d+)$/.exec(param.name);
  return match ? Number(match[1]) : 0;
}

/**
 * 个数可调的模块（描述里带 countParam，例如 EQ 的段数）：序号超过当前生效段数的项
 * 既不生效也不显示，免得面板上一排永远用不到的滑杆。
 */
function paramActive(module, item, param) {
  if (!module?.countParam) return true;
  const index = paramIndex(param);
  if (!index) return true;
  return index <= activeBandCount(item, module);
}

// EQ 各段的频率范围，加载时一次性算好存表，渲染时只查表。
// layout=0 对数等分：60Hz~16kHz 按段数等分；layout=1 倍频程：固定 31.5Hz~16kHz 的标准中心频率。
const EQ_LAYOUT_PARAM = 'layout';
const EQ_OCTAVE_CENTERS = [31.5, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
const EQ_DIVIDED_RANGES = buildDividedRanges(12);
const EQ_OCTAVE_LABELS = EQ_OCTAVE_CENTERS.map(formatCenter);

/** 中心频率的显示：1kHz 以下用 Hz（保留 31.5 这样的小数），以上用 kHz。 */
function formatCenter(hz) {
  if (hz < 1000) return `${Number.isInteger(hz) ? hz : hz.toFixed(1)}Hz`;
  return `${Math.round(hz / 100) / 10}kHz`;
}

function formatRange(from, to) {
  const tenth = (hz) => Math.round(hz * 10) / 10;
  return from >= 1000
    ? `${tenth(from / 1000)}~${tenth(to / 1000)}kHz`
    : `${Math.round(from)}~${Math.round(to)}Hz`;
}

function buildDividedRanges(max) {
  const lowest = 60;
  const highest = 16000;
  const table = [];
  for (let count = 1; count <= max; count += 1) {
    const ranges = [];
    for (let band = 1; band <= count; band += 1) {
      const from = lowest * Math.pow(highest / lowest, (band - 1) / count);
      const to = lowest * Math.pow(highest / lowest, band / count);
      ranges.push(formatRange(from, to));
    }
    table.push(ranges);
  }
  return table;
}

function isOctaveLayout(item) {
  return Number(item.params?.[EQ_LAYOUT_PARAM] ?? 0) === 1;
}

/** 带序号的 param 在当前段数与布局下对应的频率：倍频程显示标准中心频率，对数等分显示该段范围。 */
function bandLabel(item, module, param) {
  const index = paramIndex(param);
  if (!index || !module?.countParam) return '';
  if (isOctaveLayout(item)) return EQ_OCTAVE_LABELS[index - 1] ?? '';
  return EQ_DIVIDED_RANGES[Number(item.params?.[module.countParam] ?? 0) - 1]?.[index - 1] ?? '';
}

/** 当前真正生效的段数：倍频程只有 10 个标准中心频率，多出来的段不用。 */
function activeBandCount(item, module) {
  const count = Number(item.params?.[module.countParam] ?? 0);
  return isOctaveLayout(item) ? Math.min(count, EQ_OCTAVE_LABELS.length) : count;
}

function paramControl(target, item, module, param, onCountChange) {
  const row = el('label', 'param');
  row.append(el('span', 'param-label', bandLabel(item, module, param) || param.label || param.name));

  const value = Number(item.params?.[param.name] ?? param.default ?? 0);

  // 离散参数（描述里带 choices）用下拉，换值直接下发一条，不做拖动节流。
  if (param.choices?.length) {
    const select = el('select', 'select');
    param.choices.forEach((text, index) => {
      const option = el('option', '', text);
      option.value = String(index);
      select.append(option);
    });
    select.value = String(value);
    select.addEventListener('change', () => {
      const next = Number(select.value);
      if (item.params) item.params[param.name] = next;
      // 布局会影响段滑杆的数量和范围，本地先刷一遍。
      onCountChange();
      actions.updateProcessor(target, item.id, { params: { [param.name]: next } });
    });
    row.append(select);
    return row;
  }

  const step = Number(param.step) || 0.01;

  const slider = el('input', 'param-slider');
  slider.type = 'range';
  slider.min = String(param.min ?? 0);
  slider.max = String(param.max ?? 1);
  slider.step = String(step);
  slider.value = String(value);

  const readout = el('span', 'param-value num', formatParam(value, param));
  slider.addEventListener('pointerdown', () => markDragging(true));
  slider.addEventListener('input', () => {
    readout.textContent = formatParam(Number(slider.value), param);
  });

  // 段数这一项拖动时只改本地：实时增减下方的段滑杆，松手才下发命令。
  // 拖动途中反复下发会让命令排队，面板也会跟着服务端快照来回跳。
  if (module?.countParam === param.name) {
    slider.addEventListener('input', () => {
      const count = Number(slider.value);
      if (item.params) item.params[param.name] = count;
      onCountChange();
    });
    slider.addEventListener('change', () => {
      actions.updateProcessor(target, item.id, { params: { [param.name]: Number(slider.value) } });
    });
    slider.addEventListener('dblclick', (event) => {
      event.preventDefault();
      const fallback = Number(param.default ?? 0);
      slider.value = String(fallback);
      readout.textContent = formatParam(fallback, param);
      if (item.params) item.params[param.name] = fallback;
      onCountChange();
      actions.updateProcessor(target, item.id, { params: { [param.name]: fallback } });
    });
    row.append(slider, readout);
    return row;
  }

  liveCommit(slider, (value) => {
    actions.updateProcessor(target, item.id, { params: { [param.name]: value } });
  });
  slider.addEventListener('dblclick', (event) => {
    event.preventDefault();
    const fallback = Number(param.default ?? 0);
    slider.value = String(fallback);
    readout.textContent = formatParam(fallback, param);
    actions.updateProcessor(target, item.id, { params: { [param.name]: fallback } });
  });

  row.append(slider, readout);
  return row;
}

/**
 * 隐藏开关先改本地快照再发命令：引擎命令排队时（实测可能几十秒）面板和矩阵也能立刻反映，
 * 命令失败再回滚。
 */
function patchHiddenLocal(type, id, value) {
  const list = type === 'input' ? state.snapshot.inputs : state.snapshot.outputs;
  const item = list.find((entry) => entry.id === id);
  if (item) item.hidden = value;
  refresh();

  const name = type === 'input' ? 'updateInput' : 'updateOutput';
  const args = type === 'input' ? { inputId: id, hidden: value } : { outputId: id, hidden: value };
  host.request(name, args)
    .then((snapshot) => applySnapshot(snapshot))
    .catch((error) => {
      // 宿主繁忙时命令可能只是排队超时，稍后仍会执行；只有明确失败才回滚。
      if (String(error.message).includes('未响应') || !item) return;
      item.hidden = !value;
      refresh();
      setStatus('error', error.message);
    });
}

function buildInputDrawer(focusAlias) {
  const input = state.snapshot.inputs.find((item) => item.id === drawerTarget.id);
  if (!input) {
    closeDrawer();
    return;
  }

  const body = el('div', 'drawer-body');
  const alias = drawerAlias(input, (value) => actions.patchInput(input.id, { alias: value }));
  body.append(alias.field);
  body.append(drawerGain(input.gain, (value) => actions.patchInput(input.id, { gain: value })));
  body.append(switchRow('静音', input.muted, (value) => actions.patchInput(input.id, { muted: value })));
  body.append(switchRow('禁用', input.disabled, (value) => actions.patchInput(input.id, { disabled: value })));
  body.append(switchRow('隐藏', input.hidden, (value) => patchHiddenLocal('input', input.id, value)));
  if (input.kind === 'appTakeover') {
    body.append(switchRow(
      '不阻止软件输出',
      Boolean(input.keepDefaultOutput),
      (value) => actions.patchInput(input.id, { keepDefaultOutput: value }),
      '开启后该应用继续走系统默认输出，MixLoom 只旁路采集、不改道；关闭时按中转设备改道'
    ));
  }

  if (input.kind === 'deviceLoopback') {
    body.append(switchRow(
      '跟随系统默认播放设备',
      Boolean(input.followDefaultOutput),
      (value) => actions.patchInput(input.id, { followDefaultOutput: value }),
      '系统默认播放设备一变，这条监听就自动改指过去'
    ));
  }

  body.append(processorChain({ inputId: input.id }, input.processors));

  const footer = el('div', 'drawer-actions');
  footer.append(textButton('删除', {
    icon: 'trash',
    danger: true,
    onClick: () => actions.removeEndpoint('input', input)
  }));
  footer.append(textButton('关闭', { onClick: () => closeDrawer() }));

  const subtitle = [KIND_TEXT[input.kind] ?? '输入', input.online ? '已接入' : '未接入'];
  if (input.alias) subtitle.push(input.name);

  showDrawer({
    title: displayName(input),
    subtitle: subtitle.join(' · '),
    body,
    footer,
    onClose: () => {
      drawerTarget = null;
    }
  });

  if (focusAlias) {
    alias.input.focus();
    alias.input.select();
  }
}

function buildOutputDrawer(focusAlias) {
  const output = state.snapshot.outputs.find((item) => item.id === drawerTarget.id);
  if (!output) {
    closeDrawer();
    return;
  }

  const body = el('div', 'drawer-body');
  const alias = drawerAlias(output, (value) => actions.patchOutput(output.id, { alias: value }));
  body.append(alias.field);
  body.append(drawerGain(output.gain, (value) => actions.patchOutput(output.id, { gain: value })));
  body.append(switchRow('静音', output.muted, (value) => actions.patchOutput(output.id, { muted: value })));
  body.append(switchRow('禁用', output.disabled, (value) => actions.patchOutput(output.id, { disabled: value })));
  body.append(switchRow('隐藏', output.hidden, (value) => patchHiddenLocal('output', output.id, value)));
  body.append(switchRow(
    '独占渲染（低延迟）',
    Boolean(output.exclusive),
    (value) => actions.patchOutput(output.id, { exclusive: value }),
    '开启后该设备由 MixLoom 独占，其它软件无法同时向它出声；'
      + '关闭则走共享，其它软件可同时使用，但延迟更高且会经过 Windows 音效'
  ));
  body.append(processorChain({ outputId: output.id }, output.processors));

  const footer = el('div', 'drawer-actions');
  const monitoring = state.snapshot.inputs.some(
    (input) => input.kind === 'deviceLoopback' && input.deviceId === output.deviceId
  );
  footer.append(textButton(monitoring ? '取消监听' : '监听', {
    icon: 'headphone',
    onClick: () => actions.toggleMonitor(output)
  }));
  footer.append(textButton('删除', {
    icon: 'trash',
    danger: true,
    onClick: () => actions.removeEndpoint('output', output)
  }));
  footer.append(textButton('关闭', { onClick: () => closeDrawer() }));

  const subtitle = ['输出', output.online ? '已接入' : '未接入'];
  if (output.isDefault) subtitle.push('系统默认');
  if (output.alias) subtitle.push(output.name);

  showDrawer({
    title: displayName(output),
    subtitle: subtitle.join(' · '),
    body,
    footer,
    onClose: () => {
      drawerTarget = null;
    }
  });

  if (focusAlias) {
    alias.input.focus();
    alias.input.select();
  }
}

function buildConnectionDrawer() {
  const { inputId, outputId } = drawerTarget;
  const connection = state.snapshot.connections.find((item) =>
    item.inputId === inputId && item.outputId === outputId);
  const input = state.snapshot.inputs.find((item) => item.id === inputId);
  const output = state.snapshot.outputs.find((item) => item.id === outputId);

  if (!connection || !input || !output) {
    closeDrawer();
    return;
  }

  const body = el('div', 'drawer-body');
  body.append(drawerGain(connection.gain, (value) => actions.patchConnection(inputId, outputId, { gain: value })));
  body.append(switchRow('静音', connection.muted, (value) =>
    actions.patchConnection(inputId, outputId, { muted: value })));
  body.append(processorChain({ inputId, outputId }, connection.processors));

  const footer = el('div', 'drawer-actions');
  footer.append(textButton('断开连接', {
    icon: 'trash',
    danger: true,
    onClick: async () => {
      await actions.removeConnection(inputId, outputId);
      closeDrawer();
    }
  }));
  footer.append(textButton('关闭', { onClick: () => closeDrawer() }));

  showDrawer({
    title: `${displayName(input)} → ${displayName(output)}`,
    subtitle: '连接',
    body,
    footer,
    onClose: () => {
      drawerTarget = null;
    }
  });
}

/* ---------------- 添加对话框 ---------------- */

async function openAddInputDialog() {
  const results = await Promise.allSettled([
    host.request('devices', { flow: 'capture' }),
    host.request('devices', { flow: 'render' }),
    host.request('listApps')
  ]);
  if (results[0].status === 'fulfilled') state.devices.capture = results[0].value ?? [];
  if (results[1].status === 'fulfilled') state.devices.render = results[1].value ?? [];
  if (results[2].status === 'fulfilled') state.apps = results[2].value ?? [];

  let mode = 'mic';
  let selected = null;

  const listBox = el('div', 'picker');
  const stack = el('div', 'dialog-stack');
  const seg = segmentedControl(
    [
      { value: 'mic', label: '麦克风' },
      { value: 'app', label: '应用' },
      { value: 'loopback', label: '扬声器监听' },
      { value: 'default', label: '系统默认监听' }
    ],
    mode,
    (value) => {
      mode = value;
      selected = null;
      updateList();
      confirm.disabled = true;
    }
  );
  stack.append(seg, listBox);

  const confirm = textButton('添加', {
    primary: true,
    onClick: async () => {
      if (!selected) return;
      const args = mode === 'app'
        ? { kind: 'app', processPath: selected.processPath }
        : mode === 'default'
          ? { kind: 'loopback' }
          : { kind: mode, deviceId: selected.id };
      if (await mutate('addInput', args)) {
        modal.close();
      }
    }
  });
  confirm.disabled = true;

  const modal = showModal({
    title: '添加输入',
    content: stack,
    actions: [textButton('取消', { onClick: () => modal.close() }), confirm]
  });

  updateList();

  function updateList() {
    listBox.replaceChildren();

    const defaultDevice = (state.devices.render ?? []).find((item) => item.isDefault) ?? null;
    const items = mode === 'mic'
      ? state.devices.capture
      : mode === 'app'
        ? state.apps
        : mode === 'default'
          ? (defaultDevice ? [defaultDevice] : [])
          : state.devices.render;

    if (!items.length) {
      listBox.append(el('div', 'picker-empty',
        mode === 'app' ? '没有检测到正在发声的应用' : mode === 'default' ? '没有系统默认播放设备' : '没有可用设备'));
      return;
    }

    const followed = state.snapshot.inputs.some((item) => item.followDefaultOutput);
    const taken = new Set(
      state.snapshot.inputs
        .filter((item) => item.kind === kindOf(mode))
        .map((item) => (mode === 'app' ? item.processPath : item.deviceId))
    );

    for (const item of items) {
      const key = mode === 'app' ? item.processPath : item.id;
      const already = mode === 'default' ? followed : taken.has(key);

      const row = el('button', 'pick-item');
      row.type = 'button';
      if (already) row.disabled = true;

      row.append(icon(mode === 'app' ? 'app' : mode === 'mic' ? 'mic' : 'speaker', 'pick-icon'));
      row.append(el('span', 'pick-name', item.name));
      if (mode === 'default') row.append(el('span', 'badge is-accent', '跟随默认'));
      if (already) row.append(el('span', 'badge', '已添加'));

      if (!already) {
        row.addEventListener('click', () => {
          selected = item;
          confirm.disabled = false;
          for (const node of listBox.querySelectorAll('.pick-item')) {
            node.classList.toggle('is-selected', node === row);
          }
        });
      }

      listBox.append(row);
    }
  }
}

async function openAddOutputDialog() {
  try {
    const devices = await host.request('devices', { flow: 'render' });
    state.devices.render = devices ?? [];
  } catch (error) {
    setStatus('error', error.message);
  }

  let selected = null;
  const listBox = el('div', 'picker');

  const confirm = textButton('添加', {
    primary: true,
    onClick: async () => {
      if (!selected) return;
      if (await mutate('addOutput', { deviceId: selected.id })) {
        modal.close();
      }
    }
  });
  confirm.disabled = true;

  const modal = showModal({
    title: '添加输出',
    content: listBox,
    actions: [textButton('取消', { onClick: () => modal.close() }), confirm]
  });

  const taken = new Set(state.snapshot.outputs.map((item) => item.deviceId));

  if (!state.devices.render.length) {
    listBox.append(el('div', 'picker-empty', '没有可用播放设备'));
    return;
  }

  for (const device of state.devices.render) {
    const already = taken.has(device.id);
    const row = el('button', 'pick-item');
    row.type = 'button';
    if (already) row.disabled = true;
    row.append(icon('speaker', 'pick-icon'));
    row.append(el('span', 'pick-name', device.name));
    if (device.isDefault) row.append(el('span', 'badge is-accent', '默认'));
    if (already) row.append(el('span', 'badge', '已添加'));

    if (!already) {
      row.addEventListener('click', () => {
        selected = device;
        confirm.disabled = false;
        for (const node of listBox.querySelectorAll('.pick-item')) {
          node.classList.toggle('is-selected', node === row);
        }
      });
    }

    listBox.append(row);
  }
}

async function openAddConnectionDialog() {
  const inputs = state.snapshot.inputs.filter((item) => !item.disabled);
  const outputs = state.snapshot.outputs.filter((item) => !item.disabled);

  if (!inputs.length || !outputs.length) {
    setStatus('warn', '需要至少一个输入和一个输出');
    return;
  }

  const inputSelect = el('select', 'select');
  const outputSelect = el('select', 'select');
  for (const item of inputs) {
    const option = el('option', null, displayName(item));
    option.value = item.id;
    inputSelect.append(option);
  }
  for (const item of outputs) {
    const option = el('option', null, displayName(item));
    option.value = item.id;
    outputSelect.append(option);
  }

  const content = el('div', 'dialog-stack');
  const inputField = el('label', 'field');
  inputField.append(el('span', 'field-label', '输入'), inputSelect);
  const outputField = el('label', 'field');
  outputField.append(el('span', 'field-label', '输出'), outputSelect);
  content.append(inputField, outputField);

  const confirm = textButton('创建', {
    primary: true,
    onClick: async () => {
      if (await mutate('connect', { inputId: inputSelect.value, outputId: outputSelect.value })) {
        modal.close();
      }
    }
  });

  const modal = showModal({
    title: '新建连接',
    content,
    actions: [textButton('取消', { onClick: () => modal.close() }), confirm]
  });

  const sync = () => {
    const exists = state.snapshot.connections.some((item) =>
      item.inputId === inputSelect.value && item.outputId === outputSelect.value);
    confirm.disabled = exists;
    confirm.dataset.tip = exists ? '这两个端点已经连接' : '创建连接';
  };

  inputSelect.addEventListener('change', sync);
  outputSelect.addEventListener('change', sync);
  sync();
}

function segmentedControl(options, value, onChange) {
  const wrap = el('div', 'segmented');
  for (const option of options) {
    const button = el('button', 'segmented-item');
    button.type = 'button';
    button.classList.toggle('is-active', option.value === value);
    button.append(el('span', null, option.label));
    button.addEventListener('click', () => {
      if (option.value === value) return;
      value = option.value;
      for (const node of wrap.querySelectorAll('.segmented-item')) {
        node.classList.toggle('is-active', node === button);
      }
      onChange(option.value);
    });
    wrap.append(button);
  }
  return wrap;
}

function kindOf(mode) {
  if (mode === 'app') return 'appTakeover';
  if (mode === 'loopback' || mode === 'default') return 'deviceLoopback';
  return 'microphone';
}

/* ---------------- 日志 ---------------- */

async function openLogDialog() {
  let logs = [];
  try {
    logs = await host.request('log', { take: 200 });
  } catch (error) {
    setStatus('error', `读取日志失败：${error.message}`);
    return;
  }

  const list = el('div', 'log-list');
  if (!logs.length) {
    list.append(el('div', 'picker-empty', '没有日志记录'));
  }

  for (const entry of logs) {
    const line = el('div', `log-line is-${entry.level}`);
    line.append(el('span', 'log-time', new Date(entry.time).toLocaleTimeString()));
    line.append(el('span', 'log-area', entry.area));
    line.append(el('span', 'log-message', entry.message));
    list.append(line);
  }

  const modal = showModal({
    title: '最近日志',
    content: list,
    actions: [textButton('关闭', { onClick: () => modal.close() })]
  });
}
