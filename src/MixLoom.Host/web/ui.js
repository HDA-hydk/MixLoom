// MixLoom Next — 通用 UI 原语。视图层只描述结构，交互细节在这里统一。
// 悬浮提示是唯一的全局浮层：所有解释性文字都放 data-tip，不再用 CSS 伪元素（会被侧栏裁切）。

const SVG_NS = 'http://www.w3.org/2000/svg';

export function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text != null) node.textContent = text;
  return node;
}

export function icon(name, className) {
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('class', className ? `icon ${className}` : 'icon');
  svg.setAttribute('aria-hidden', 'true');
  const use = document.createElementNS(SVG_NS, 'use');
  use.setAttribute('href', `icons.svg#${name}`);
  svg.append(use);
  return svg;
}

export function iconButton(name, tip, onClick, modifier = '') {
  const button = el('button', `icon-btn ${modifier}`.trim());
  button.type = 'button';
  if (tip) button.dataset.tip = tip;
  button.append(icon(name));
  if (onClick) {
    button.addEventListener('click', (event) => {
      event.stopPropagation();
      onClick(event);
    });
  }
  return button;
}

export function textButton(label, options = {}) {
  const { icon: iconName, primary, danger, tip, onClick, modifier = '' } = options;
  const button = el('button', ['btn', primary ? 'is-primary' : '', danger ? 'is-danger' : '', modifier]
    .filter(Boolean)
    .join(' '));
  button.type = 'button';
  if (tip) button.dataset.tip = tip;
  if (iconName) button.append(icon(iconName));
  button.append(el('span', null, label));
  if (onClick) button.addEventListener('click', onClick);
  return button;
}

export function searchField(value, placeholder, onInput) {
  const wrap = el('div', 'search-field');
  wrap.append(icon('search'));
  const input = el('input');
  input.type = 'search';
  input.placeholder = placeholder;
  input.value = value ?? '';
  input.addEventListener('input', () => onInput(input.value));
  input.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && input.value) {
      input.value = '';
      onInput('');
    }
  });
  wrap.append(input);
  return wrap;
}

export function segmented(options, value, onChange) {
  const wrap = el('div', 'segmented');
  wrap.setAttribute('role', 'tablist');
  for (const option of options) {
    const button = el('button', 'segmented-item');
    button.type = 'button';
    button.setAttribute('role', 'tab');
    const active = option.value === value;
    button.classList.toggle('is-active', active);
    button.setAttribute('aria-selected', String(active));
    if (option.icon) button.append(icon(option.icon));
    button.append(el('span', null, option.label));
    button.addEventListener('click', () => {
      if (option.value !== value) onChange(option.value);
    });
    wrap.append(button);
  }
  return wrap;
}

export function toggleChip(label, active, onChange) {
  const button = el('button', active ? 'chip is-active' : 'chip');
  button.type = 'button';
  button.setAttribute('aria-pressed', String(active));
  button.append(el('span', null, label));
  // 自己翻转状态：调用方的 update() 只重建内容区、不重建工具栏，
  // 用闭包里的 active 会导致第二次点击仍是同一个值（关不掉）。
  button.addEventListener('click', () => {
    const next = !button.classList.contains('is-active');
    button.classList.toggle('is-active', next);
    button.setAttribute('aria-pressed', String(next));
    onChange(next);
  });
  return button;
}

export function switchRow(label, checked, onChange, tip) {
  const row = el('label', 'switch-row');
  const text = el('span', 'switch-label', label);
  if (tip) text.dataset.tip = tip;
  const input = el('input');
  input.type = 'checkbox';
  input.checked = checked;
  input.addEventListener('change', () => onChange(input.checked));
  const track = el('span', 'switch');
  track.append(el('span', 'switch-knob'));
  row.append(text, input, track);
  return row;
}

/* ---------------- 悬浮提示 ---------------- */

let tooltipNode = null;
let tipTarget = null;

export function initTooltip() {
  tooltipNode = document.getElementById('tooltip');

  document.addEventListener('pointerover', (event) => {
    const target = event.target instanceof Element ? event.target.closest('[data-tip]') : null;
    if (!target || target === tipTarget) return;
    showTip(target);
  });

  document.addEventListener('pointerout', (event) => {
    const target = event.target instanceof Element ? event.target.closest('[data-tip]') : null;
    if (target && target === tipTarget) hideTip();
  });

  document.addEventListener('focusin', (event) => {
    const target = event.target instanceof Element ? event.target.closest('[data-tip]') : null;
    if (target) showTip(target);
  });

  document.addEventListener('focusout', hideTip);
  document.addEventListener('pointerdown', hideTip, true);
  window.addEventListener('blur', hideTip);
  window.addEventListener('resize', hideTip);
  window.addEventListener('scroll', hideTip, true);
}

function showTip(target) {
  const text = target.dataset.tip;
  if (!text || !tooltipNode) return;
  tipTarget = target;
  tooltipNode.textContent = text;
  tooltipNode.classList.add('is-open');

  const anchor = target.getBoundingClientRect();
  const box = tooltipNode.getBoundingClientRect();
  const margin = 8;

  // 先按下方摆放，放不下再翻到上方，最后夹进视口，保证侧栏边缘也不会撑出滚动条。
  let left = anchor.left + anchor.width / 2 - box.width / 2;
  left = Math.min(Math.max(margin, left), window.innerWidth - box.width - margin);

  let top = anchor.bottom + margin;
  if (top + box.height > window.innerHeight - margin) {
    top = anchor.top - box.height - margin;
  }

  tooltipNode.style.left = `${Math.round(left)}px`;
  tooltipNode.style.top = `${Math.round(Math.max(margin, top))}px`;
}

function hideTip() {
  if (!tooltipNode) return;
  tipTarget = null;
  tooltipNode.classList.remove('is-open');
}

/* ---------------- 弹出菜单 ---------------- */

let menuNode = null;

export function showMenu(anchor, items) {
  closeMenu();
  const menu = el('div', 'menu');
  menu.setAttribute('role', 'menu');

  for (const item of items) {
    const button = el('button', `menu-item ${item.danger ? 'is-danger' : ''}`.trim());
    button.type = 'button';
    button.setAttribute('role', 'menuitem');
    if (item.icon) button.append(icon(item.icon));
    button.append(el('span', null, item.label));
    if (item.disabled) {
      button.disabled = true;
    } else {
      button.addEventListener('click', () => {
        closeMenu();
        item.onSelect();
      });
    }
    menu.append(button);
  }

  document.body.append(menu);
  const rect = anchor.getBoundingClientRect();
  const box = menu.getBoundingClientRect();
  let left = rect.right - box.width;
  let top = rect.bottom + 4;
  if (top + box.height > window.innerHeight - 8) {
    top = rect.top - box.height - 4;
  }
  menu.style.left = `${Math.round(Math.max(8, left))}px`;
  menu.style.top = `${Math.round(Math.max(8, top))}px`;

  menuNode = menu;
  setTimeout(() => document.addEventListener('pointerdown', onMenuOutside), 0);
}

function onMenuOutside(event) {
  if (menuNode && !menuNode.contains(event.target)) closeMenu();
}

export function closeMenu() {
  if (!menuNode) return;
  menuNode.remove();
  menuNode = null;
  document.removeEventListener('pointerdown', onMenuOutside);
}

/**
 * 推子拖动期间把视图刷新挂起，避免 4Hz 推送在拖动中重建 DOM 造成卡顿。
 */
export function markDragging(active) {
  if (active) {
    document.documentElement.dataset.dragging = '1';
    return;
  }

  if (document.documentElement.dataset.dragging !== '1') return;
  delete document.documentElement.dataset.dragging;
  window.dispatchEvent(new CustomEvent('mixloom:dragend'));
}

/**
 * 拖动中实时提交：首次输入立即生效，之后按 interval 节流，松手再补一次最终值。
 * 同时在途只允许一条命令：宿主处理不过来时不再堆队列，只保留最新值，
 * 否则拖动几秒后最后一条会排在队尾，松手要等一两秒才生效。
 */
export function liveCommit(slider, commit, interval = 50) {
  let last = 0;
  let timer = 0;
  let pending = null;
  let latest = null;
  let inflight = false;

  const dispatch = (value) => {
    let result;
    try {
      result = commit(value);
    } catch {
      return;
    }

    if (!result || typeof result.then !== 'function') {
      return;
    }

    inflight = true;
    result.catch(() => {}).then(() => {
      inflight = false;
      if (latest == null) return;
      const next = latest;
      latest = null;
      dispatch(next);
    });
  };

  const send = (value) => {
    if (inflight) {
      latest = value;
      return;
    }

    dispatch(value);
  };

  const flush = () => {
    timer = 0;
    if (pending == null) return;
    const value = pending;
    pending = null;
    last = performance.now();
    send(value);
  };

  slider.addEventListener('input', () => {
    const value = Number(slider.value);
    const now = performance.now();

    if (now - last >= interval) {
      last = now;
      pending = null;
      send(value);
      return;
    }

    pending = value;
    if (!timer) timer = setTimeout(flush, Math.max(8, interval - (now - last)));
  });

  slider.addEventListener('change', () => {
    if (timer) {
      clearTimeout(timer);
      timer = 0;
    }

    pending = null;
    last = performance.now();
    send(Number(slider.value));
    markDragging(false);
  });

  // 松手兜底：即使全局 pointerup 没落到 window，也不会让「拖动中」一直挂着。
  const release = () => markDragging(false);
  slider.addEventListener('pointerup', release);
  slider.addEventListener('pointercancel', release);
  slider.addEventListener('keyup', release);
}

/* ---------------- 对话框 ---------------- */

export function showModal({ title, content, actions = [], onClose }) {
  const veil = el('div', 'modal-veil');
  const modal = el('div', 'modal');

  const head = el('div', 'modal-head');
  head.append(el('h2', 'modal-title', title));
  head.append(iconButton('close', '关闭', () => close(), 'modal-close'));

  const body = el('div', 'modal-body');
  if (content) body.append(content);

  const foot = el('div', 'modal-foot');
  if (actions.length) foot.append(...actions);

  modal.append(head, body, foot);
  veil.append(modal);
  document.body.append(veil);

  let closed = false;
  function close() {
    if (closed) return;
    closed = true;
    veil.remove();
    document.removeEventListener('keydown', onKey);
    onClose?.();
  }

  function onKey(event) {
    if (event.key === 'Escape') close();
  }

  document.addEventListener('keydown', onKey);
  veil.addEventListener('pointerdown', (event) => {
    if (event.target === veil) close();
  });

  return {
    close,
    setContent(node) {
      body.replaceChildren(node);
    },
    setActions(nodes) {
      foot.replaceChildren(...nodes);
    }
  };
}

export function showConfirm({ title, message, confirmLabel = '确定', danger = false }) {
  return new Promise((resolve) => {
    let settled = false;
    const finish = (value) => {
      if (settled) return;
      settled = true;
      modal.close();
      resolve(value);
    };

    const modal = showModal({
      title,
      content: el('div', 'dialog-text', message),
      actions: [
        textButton('取消', { onClick: () => finish(false) }),
        textButton(confirmLabel, {
          primary: !danger,
          danger,
          onClick: () => finish(true)
        })
      ],
      onClose: () => finish(false)
    });
  });
}

/* ---------------- 右侧抽屉 ---------------- */

let drawer = null;

export function showDrawer({ title, subtitle, body, footer, onClose }) {
  if (!drawer) {
    const veil = el('div', 'drawer-veil');
    const panel = el('aside', 'drawer');
    panel.setAttribute('role', 'dialog');

    const head = el('div', 'drawer-head');
    const titles = el('div', 'drawer-titles');
    const titleNode = el('div', 'drawer-title');
    const subNode = el('div', 'drawer-sub');
    titles.append(titleNode, subNode);

    const closeButton = iconButton('close', '关闭', () => closeDrawer());
    head.append(titles, closeButton);

    const bodyNode = el('div', 'drawer-body');
    const footNode = el('div', 'drawer-foot');
    panel.append(head, bodyNode, footNode);
    veil.append(panel);
    veil.addEventListener('pointerdown', (event) => {
      if (event.target === veil) closeDrawer();
    });

    document.body.append(veil);
    document.addEventListener('keydown', onDrawerKey);

    drawer = { veil, titleNode, subNode, bodyNode, footNode, onClose: null };
  }

  drawer.onClose = onClose ?? null;
  drawer.titleNode.textContent = title ?? '';
  drawer.subNode.textContent = subtitle ?? '';
  drawer.subNode.hidden = !subtitle;
  drawer.bodyNode.replaceChildren(...(body ? [body] : []));
  drawer.footNode.replaceChildren(...(footer ? [footer] : []));
  drawer.footNode.hidden = !footer;
}

function onDrawerKey(event) {
  if (event.key === 'Escape') closeDrawer();
}

export function closeDrawer() {
  if (!drawer) return;
  const onClose = drawer.onClose;
  drawer.veil.remove();
  document.removeEventListener('keydown', onDrawerKey);
  drawer = null;
  onClose?.();
}
