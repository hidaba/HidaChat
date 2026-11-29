'use strict';

const fs = require('fs');
const path = require('path');
const vm = require('vm');
const assert = require('assert');

const scriptPath = path.join(__dirname, '..', 'Scripts', 'notification.js');
const rawScript = fs.readFileSync(scriptPath, 'utf8').replace('$$BRIDGE_TOKEN$$', JSON.stringify('test-token-123'));

function makeElement(spec) {
  const el = {
    tagName: (spec.tag || 'DIV').toUpperCase(),
    className: spec.className || '',
    id: spec.id || '',
    textContent: spec.textContent || '',
    outerHTML: spec.outerHTML || '<div></div>',
    attrs: spec.attrs || {},
    children: [],
    parentNode: null,
    parentElement: null,
    classList: {
      contains(cls) {
        return (el.className || '').split(/\s+/).includes(cls);
      }
    },
    getAttribute(name) {
      return Object.prototype.hasOwnProperty.call(el.attrs, name) ? el.attrs[name] : null;
    },
    querySelector(sel) {
      return el.querySelectorAll(sel)[0] || null;
    },
    querySelectorAll(sel) {
      const parts = sel.split(',').map(s => s.trim()).filter(Boolean);
      const out = [];
      function walk(node) {
        for (const child of node.children) {
          if (parts.some(p => matchesSelector(child, p))) out.push(child);
          walk(child);
        }
      }
      walk(el);
      return out;
    },
    closest(sel) {
      const parts = sel.split(',').map(s => s.trim()).filter(Boolean);
      let cur = el;
      while (cur) {
        if (parts.some(p => matchesSelector(cur, p))) return cur;
        cur = cur.parentElement;
      }
      return null;
    },
    contains(other) {
      let cur = other;
      while (cur) {
        if (cur === el) return true;
        cur = cur.parentElement;
      }
      return false;
    },
    cloneNode(deep) {
      const copy = makeElement({
        tag: el.tagName,
        className: el.className,
        id: el.id,
        textContent: el.textContent,
        attrs: Object.assign({}, el.attrs)
      });
      if (deep) {
        for (const c of el.children) {
          copy.appendChild(c.cloneNode(true));
        }
      }
      return copy;
    },
    appendChild(child) {
      child.parentNode = el;
      child.parentElement = el;
      el.children.push(child);
      return child;
    },
    removeChild(child) {
      const idx = el.children.indexOf(child);
      if (idx !== -1) el.children.splice(idx, 1);
      child.parentNode = null;
      child.parentElement = null;
      el.textContent = el.children.map(c => c.textContent).join(' ').trim();
      return child;
    }
  };
  return el;
}

function matchesSelector(el, sel) {
  if (!el) return false;
  if (matchesSimple(el, sel)) return true;
  const tokens = sel.match(/(?:[^\s"\[\]]+|"[^"]*"|\[[^\]]*\])+/g) || [sel];
  if (tokens.length > 1) {
    if (!matchesSimple(el, tokens[tokens.length - 1])) return false;
    let cur = el.parentElement;
    for (let i = tokens.length - 2; i >= 0; i--) {
      while (cur && !matchesSimple(cur, tokens[i])) cur = cur.parentElement;
      if (!cur) return false;
      cur = cur.parentElement;
    }
    return true;
  }
  return false;
}

function matchesSimple(el, sel) {
  if (sel === 'li' || sel === 'span' || sel === 'div' || sel === 'a' || sel === 'h3' || sel === 'img' || sel === 'header' || sel === 'button' || sel === 'p') {
    return el.tagName.toLowerCase() === sel;
  }
  if (sel.startsWith('#')) {
    return el.id === sel.slice(1);
  }
  if (sel.startsWith('.')) {
    const classes = sel.slice(1).split('.');
    return classes.every(c => el.classList.contains(c));
  }
  const tagClassMatch = sel.match(/^([a-z0-9]+)\.([a-z0-9_-]+)$/i);
  if (tagClassMatch) {
    return el.tagName.toLowerCase() === tagClassMatch[1].toLowerCase() && el.classList.contains(tagClassMatch[2]);
  }
  const attrContains = sel.match(/^([a-z0-9]*)?\[([^=\]]+)\*="([^"]+)"(?:\s*i)?\]$/i);
  if (attrContains) {
    if (attrContains[1] && el.tagName.toLowerCase() !== attrContains[1].toLowerCase()) return false;
    const val = attrContains[2] === 'class' ? el.className : (el.getAttribute(attrContains[2]) || '');
    return val.toLowerCase().includes(attrContains[3].toLowerCase());
  }
  const attrStarts = sel.match(/^([a-z0-9]*)?\[([^=\]]+)\^="([^"]+)"\]$/i);
  if (attrStarts) {
    if (attrStarts[1] && el.tagName.toLowerCase() !== attrStarts[1].toLowerCase()) return false;
    const val = attrStarts[2] === 'id' ? el.id : (el.getAttribute(attrStarts[2]) || '');
    return val.startsWith(attrStarts[3]);
  }
  const attrEq = sel.match(/^([a-z0-9]*)?\[([^=\]]+)="([^"]+)"\]$/i);
  if (attrEq) {
    if (attrEq[1] && el.tagName.toLowerCase() !== attrEq[1].toLowerCase()) return false;
    const val = el.getAttribute(attrEq[2]);
    return val === attrEq[3];
  }
  const attrPresent = sel.match(/^([a-z0-9]*)?\[([^=\]]+)\]$/i);
  if (attrPresent) {
    if (attrPresent[1] && el.tagName.toLowerCase() !== attrPresent[1].toLowerCase()) return false;
    return el.getAttribute(attrPresent[2]) !== null;
  }
  return false;
}

function runScenario(hostname, title, rootEl) {
  const messages = [];
  function FakeNotification() {}
  FakeNotification.permission = 'granted';

  const doc = {
    title,
    hidden: false,
    readyState: 'complete',
    head: null,
    querySelector(sel) { return rootEl.querySelector(sel); },
    querySelectorAll(sel) { return rootEl.querySelectorAll(sel); },
    addEventListener() {}
  };

  const sandbox = {
    window: null,
    self: null,
    top: null,
    document: doc,
    Document: { prototype: {} },
    HTMLDocument: { prototype: {} },
    location: { hostname },
    navigator: {},
    console: { log() {}, warn() {}, error() {} },
    setTimeout() { return 1; },
    clearTimeout() {},
    MutationObserver: function() { this.observe = function() {}; },
    Notification: FakeNotification,
    ServiceWorkerRegistration: { prototype: { showNotification() {} } },
    chrome: { webview: { postMessage(msg) { messages.push(msg); } } }
  };
  sandbox.window = sandbox;
  sandbox.self = sandbox;
  sandbox.top = sandbox;
  sandbox.addEventListener = function() {};

  vm.runInNewContext(rawScript, sandbox);
  return { sandbox, messages };
}

// 1. WhatsApp Web unread extraction
{
  const root = makeElement({ tag: 'div' });
  const row = makeElement({ tag: 'div', attrs: { 'data-testid': 'cell-frame-container' } });
  const titleWrap = makeElement({ tag: 'div', attrs: { 'data-testid': 'cell-frame-title' } });
  titleWrap.appendChild(makeElement({ tag: 'span', textContent: 'Mario Rossi', attrs: { title: 'Mario Rossi' } }));
  const secWrap = makeElement({ tag: 'div', attrs: { 'data-testid': 'cell-frame-secondary' } });
  secWrap.appendChild(makeElement({ tag: 'span', textContent: 'Ciao!\nCi vediamo alle 15?', attrs: { dir: 'ltr' } }));
  const badge = makeElement({ tag: 'span', textContent: '2', attrs: { 'data-testid': 'unread-count' } });
  row.appendChild(titleWrap);
  row.appendChild(secWrap);
  row.appendChild(badge);
  root.appendChild(row);

  const { messages, sandbox } = runScenario('web.whatsapp.com', '(2) WhatsApp', root);
  const unread = messages.find(m => m.type === 'UNREAD_COUNT_CHANGED');
  assert(unread, 'WhatsApp UNREAD_COUNT_CHANGED emitted');
  assert.strictEqual(unread.unreadCount, 2);
  assert.strictEqual(unread.latestChatTitle, 'Mario Rossi');
  assert.strictEqual(unread.latestMessageText, 'Ciao! Ci vediamo alle 15?');

  // Ensure generic favicon icon is ignored when no media thumbnail exists in DOM
  new sandbox.Notification('Mario Rossi', { body: 'Ciao 👍', icon: 'https://web.whatsapp.com/favicon.ico' });
  const notif = messages.find(m => m.type === 'NOTIFICATION_RECEIVED');
  assert(notif, 'Notification with favicon icon emitted');
  assert.strictEqual(notif.thumbnailUrl, '', 'Ignored generic favicon icon URL');
}

// 5. Modern WhatsApp DOM (_ak8q/_ak8k without data-testid="cell-frame-title"), filter pill, and inner tabindex="-1"
{
  const root = makeElement({ tag: 'div' });
  // Filter pill "Non letti" above #pane-side must be ignored
  const tablist = makeElement({ tag: 'div', attrs: { role: 'tablist' } });
  tablist.appendChild(makeElement({ tag: 'span', textContent: 'Non letti', attrs: { 'aria-label': 'Non letti' } }));
  root.appendChild(tablist);

  const row = makeElement({ tag: 'div', attrs: { role: 'listitem' } });
  const titleBox = makeElement({ tag: 'div', className: '_ak8q' });
  titleBox.appendChild(makeElement({ tag: 'span', attrs: { dir: 'auto' }, textContent: '' }));
  titleBox.appendChild(makeElement({ tag: 'span', textContent: 'Marco Bianchi', attrs: { dir: 'auto', title: 'Marco Bianchi' } }));
  const prevBox = makeElement({ tag: 'div', className: '_ak8k' });
  prevBox.appendChild(makeElement({ tag: 'span', textContent: 'Ci sentiamo dopo', attrs: { dir: 'ltr' } }));
  const badgeWrap = makeElement({ tag: 'div', attrs: { tabindex: '-1' } });
  badgeWrap.appendChild(makeElement({ tag: 'span', textContent: '1', attrs: { 'aria-label': '1 messaggio non letto' } }));
  row.appendChild(titleBox);
  row.appendChild(prevBox);
  row.appendChild(badgeWrap);
  root.appendChild(row);

  const { messages, sandbox } = runScenario('web.whatsapp.com', '(1) WhatsApp', root);
  const unread = messages.find(m => m.type === 'UNREAD_COUNT_CHANGED');
  assert(unread, 'Modern WhatsApp UNREAD_COUNT_CHANGED emitted');
  assert.strictEqual(unread.latestChatTitle, 'Marco Bianchi');
  assert.strictEqual(unread.latestMessageText, 'Ci sentiamo dopo');

  // Generic notification title "WhatsApp" must fall back to DOM sender
  new sandbox.Notification('WhatsApp', { body: 'Ci sentiamo dopo' });
  const notif = messages.find(m => m.type === 'NOTIFICATION_RECEIVED');
  assert(notif, 'Generic-title WhatsApp Notification emitted');
  assert.strictEqual(notif.title, 'Marco Bianchi');
}

// 6. WhatsApp #main header fallback + generic "WhatsApp" notification with "Sender: body"
{
  const root = makeElement({ tag: 'div' });
  const main = makeElement({ tag: 'div', id: 'main' });
  const header = makeElement({ tag: 'header' });
  header.appendChild(makeElement({ tag: 'span', textContent: 'Elena Verdi', attrs: { title: 'Elena Verdi', dir: 'auto' } }));
  main.appendChild(header);
  root.appendChild(main);

  const { messages } = runScenario('web.whatsapp.com', '(1) WhatsApp', root);
  const unread = messages.find(m => m.type === 'UNREAD_COUNT_CHANGED');
  assert(unread, 'WhatsApp #main header fallback UNREAD_COUNT_CHANGED emitted');
  assert.strictEqual(unread.latestChatTitle, 'Elena Verdi');

  // Also verify "Sender: body" split when DOM has no chat title at all
  const emptyRoot = makeElement({ tag: 'div' });
  const res2 = runScenario('web.whatsapp.com', 'WhatsApp', emptyRoot);
  new res2.sandbox.Notification('WhatsApp', { body: 'Luca: Arrivo subito' });
  const notif2 = res2.messages.find(m => m.type === 'NOTIFICATION_RECEIVED');
  assert(notif2, 'Sender-in-body Notification emitted');
  assert.strictEqual(notif2.title, 'Luca');
  assert.strictEqual(notif2.body, 'Arrivo subito');
}

// 7. Telegram Web A skips folder tabs & muted chats to pick unmuted sender
{
  const root = makeElement({ tag: 'div' });
  const tabList = makeElement({ tag: 'div', className: 'TabList' });
  const tab = makeElement({ tag: 'div', className: 'Tab' });
  tab.appendChild(makeElement({ tag: 'span', className: 'Badge unread', textContent: '9' }));
  tabList.appendChild(tab);
  root.appendChild(tabList);

  const mutedItem = makeElement({ tag: 'div', className: 'ListItem Chat muted' });
  mutedItem.appendChild(makeElement({ tag: 'h3', className: 'fullName', textContent: 'Canale Silenziato' }));
  mutedItem.appendChild(makeElement({ tag: 'div', className: 'Badge unread muted', textContent: '8' }));
  root.appendChild(mutedItem);

  const activeItem = makeElement({ tag: 'div', className: 'ListItem Chat' });
  activeItem.appendChild(makeElement({ tag: 'h3', className: 'fullName', textContent: 'Paola Neri' }));
  activeItem.appendChild(makeElement({ tag: 'p', className: 'last-message', textContent: 'Ok perfetto!' }));
  activeItem.appendChild(makeElement({ tag: 'div', className: 'Badge unread', textContent: '1' }));
  root.appendChild(activeItem);

  const { messages } = runScenario('web.telegram.org', '(9) Telegram', root);
  const unread = messages.find(m => m.type === 'UNREAD_COUNT_CHANGED');
  assert(unread, 'Telegram Web A UNREAD_COUNT_CHANGED emitted');
  assert.strictEqual(unread.latestChatTitle, 'Paola Neri');
  assert.strictEqual(unread.latestMessageText, 'Ok perfetto!');
}

// 8. Telegram active chat fallback when only folder badge / title updates and Notification body is generic
{
  const root = makeElement({ tag: 'div' });
  const chatInfo = makeElement({ tag: 'div', className: 'ChatInfo' });
  chatInfo.appendChild(makeElement({ tag: 'h3', className: 'fullName', textContent: 'Andrea Conti' }));
  root.appendChild(chatInfo);

  const msgList = makeElement({ tag: 'div', className: 'MessageList' });
  const msg = makeElement({ tag: 'div', className: 'Message' });
  const textContent = makeElement({ tag: 'div', className: 'text-content' });
  textContent.appendChild(makeElement({ tag: 'span', textContent: 'Ci vediamo alle 20?' }));
  textContent.appendChild(makeElement({ tag: 'span', className: 'MessageMeta', textContent: '18:45' }));
  msg.appendChild(textContent);
  msgList.appendChild(msg);
  root.appendChild(msgList);

  const { messages, sandbox } = runScenario('web.telegram.org', '(1) Telegram', root);
  const unread = messages.find(m => m.type === 'UNREAD_COUNT_CHANGED');
  assert(unread, 'Telegram active chat UNREAD_COUNT_CHANGED emitted');
  assert.strictEqual(unread.latestChatTitle, 'Andrea Conti');
  assert.strictEqual(unread.latestMessageText, 'Ci vediamo alle 20?');

  new sandbox.Notification('Telegram', { body: 'Nuovo messaggio ricevuto' });
  const notif = messages.find(m => m.type === 'NOTIFICATION_RECEIVED');
  assert(notif, 'Telegram generic Notification emitted');
  assert.strictEqual(notif.title, 'Andrea Conti');
  assert.strictEqual(notif.body, 'Ci vediamo alle 20?');
}

// 2. Telegram Web unread extraction (strips trailing badge digits from subtitle)
{
  const root = makeElement({ tag: 'div' });
  const item = makeElement({ tag: 'div', className: 'ListItem' });
  item.appendChild(makeElement({ tag: 'div', className: 'peer-title', textContent: 'Gruppo Dev' }));
  const sub = makeElement({ tag: 'div', className: 'dialog-subtitle', textContent: 'Build completata 4' });
  sub.appendChild(makeElement({ tag: 'span', textContent: 'Build completata' }));
  sub.appendChild(makeElement({ tag: 'span', className: 'Badge unread', textContent: '4' }));
  item.appendChild(sub);
  root.appendChild(item);

  const { messages } = runScenario('web.telegram.org', '(4) Telegram', root);
  const unread = messages.find(m => m.type === 'UNREAD_COUNT_CHANGED');
  assert(unread, 'Telegram UNREAD_COUNT_CHANGED emitted');
  assert.strictEqual(unread.unreadCount, 4);
  assert.strictEqual(unread.latestChatTitle, 'Gruppo Dev');
  assert.strictEqual(unread.latestMessageText, 'Build completata');
}

// 3. Discord unread mention + message preview extraction
{
  const root = makeElement({ tag: 'div' });
  const link = makeElement({ tag: 'a', attrs: { 'data-list-item-id': 'channels___123', 'aria-label': '#announcements, 2 mentions' } });
  link.appendChild(makeElement({ tag: 'div', className: 'numberBadge__40d6f', textContent: '2' }));
  root.appendChild(link);
  const msgLi = makeElement({ tag: 'li', id: 'chat-messages-999' });
  msgLi.appendChild(makeElement({ tag: 'div', id: 'message-content-999', textContent: 'Nuova release v1.5.14 disponibile!' }));
  root.appendChild(msgLi);

  const { messages, sandbox } = runScenario('discord.com', '(2) Discord', root);
  const unread = messages.find(m => m.type === 'UNREAD_COUNT_CHANGED');
  assert(unread, 'Discord UNREAD_COUNT_CHANGED emitted');
  assert.strictEqual(unread.unreadCount, 2);
  assert.strictEqual(unread.latestChatTitle, '#announcements');
  assert.strictEqual(unread.latestMessageText, 'Nuova release v1.5.14 disponibile!');

  // Also test CustomNotification fallback when body is empty
  new sandbox.Notification('Discord Alert', { body: '', image: 'https://cdn.discordapp.com/attachments/1/2/photo.png' });
  const notif = messages.find(m => m.type === 'NOTIFICATION_RECEIVED');
  assert(notif, 'CustomNotification emitted NOTIFICATION_RECEIVED');
  assert.strictEqual(notif.title, 'Discord Alert');
  assert.strictEqual(notif.body, 'Nuova release v1.5.14 disponibile!');
  assert.strictEqual(notif.thumbnailUrl, 'https://cdn.discordapp.com/attachments/1/2/photo.png');
}

// 4. WhatsApp emoji <img> extraction + media thumbnail extraction
{
  const root = makeElement({ tag: 'div' });
  const row = makeElement({ tag: 'div', attrs: { 'data-testid': 'cell-frame-container' } });
  const titleWrap = makeElement({ tag: 'div', attrs: { 'data-testid': 'cell-frame-title' } });
  titleWrap.appendChild(makeElement({ tag: 'span', textContent: 'Giulia', attrs: { title: 'Giulia' } }));
  const secWrap = makeElement({ tag: 'div', attrs: { 'data-testid': 'cell-frame-secondary' } });
  const msgSpan = makeElement({ tag: 'span', attrs: { dir: 'auto' } });
  msgSpan.appendChild(makeElement({ tag: 'span', textContent: 'Guarda qui' }));
  msgSpan.appendChild(makeElement({ tag: 'img', className: 'emoji', attrs: { alt: '🔥', src: 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7' } }));
  secWrap.appendChild(msgSpan);
  secWrap.appendChild(makeElement({ tag: 'img', attrs: { src: 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAEklEQVR42mNk+M9QzwAEjDAGACCKAoFF3q75AAAAAElFTkSuQmCC' } }));
  const badge = makeElement({ tag: 'span', textContent: '1', attrs: { 'data-testid': 'unread-count' } });
  row.appendChild(titleWrap);
  row.appendChild(secWrap);
  row.appendChild(badge);
  root.appendChild(row);

  const { messages } = runScenario('web.whatsapp.com', '(1) WhatsApp', root);
  const unread = messages.find(m => m.type === 'UNREAD_COUNT_CHANGED');
  assert(unread, 'WhatsApp emoji+image UNREAD_COUNT_CHANGED emitted');
  assert.strictEqual(unread.latestChatTitle, 'Giulia');
  assert.strictEqual(unread.latestMessageText, 'Guarda qui 🔥');
  assert(unread.latestThumbnailUrl.startsWith('data:image/png;base64,'), 'Extracted WhatsApp photo thumbnail');
}

console.log('PASS: notification.test.cjs (WhatsApp, Telegram, Discord, emoji/thumbnail extraction, sender fallbacks, and CustomNotification)');
