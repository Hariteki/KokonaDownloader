/** 设置的读写与会话起点。唯一使用 chrome.storage 的地方（logic.js 保持纯函数）。 */

import { normalizeSettings, defaults } from './logic.js';

const KEY_SETTINGS = 'settings';
const KEY_SESSION_START = 'sessionStartMs';
const KEY_RECENT = 'recentForwards';
const KEY_BYPASS = 'bypassOnce';
const KEY_SITE_BYPASS = 'siteBypass';
const KEY_PAUSED_BY_CAPTURE = 'pausedByCapture';

/** 一次性放行名单的有效期：浏览器重新发起下载通常在一两秒内，5 分钟足够宽松。 */
const BYPASS_TTL_MS = 5 * 60 * 1000;

export async function loadSettings() {
  const obj = await chrome.storage.local.get(KEY_SETTINGS);
  return normalizeSettings(obj && obj[KEY_SETTINGS]);
}

export async function saveSettings(patch) {
  const current = await loadSettings();
  const next = normalizeSettings(Object.assign({}, current, patch || {}));
  await chrome.storage.local.set({ [KEY_SETTINGS]: next });
  return next;
}

/**
 * 本次浏览器会话的起点。放在 storage.session（随浏览器会话结束清空、SW 重启不丢），
 * 用来挡住 Edge 会话恢复时对历史下载项的 onCreated 回放。
 */
export async function getSessionStart() {
  const obj = await chrome.storage.session.get(KEY_SESSION_START);
  if (obj && obj[KEY_SESSION_START]) return obj[KEY_SESSION_START];
  const now = Date.now();
  await chrome.storage.session.set({ [KEY_SESSION_START]: now });
  return now;
}

/** 最近转发记录（SW 重启后仍能挡重复项），写入时顺带清理 5 分钟前的老记录。 */
export async function recentForwards() {
  const obj = await chrome.storage.session.get(KEY_RECENT);
  return (obj && obj[KEY_RECENT]) || {};
}

export async function markForwarded(key) {
  const now = Date.now();
  const map = await recentForwards();
  const next = {};
  for (const [k, at] of Object.entries(map)) {
    if (now - at < 5 * 60 * 1000) next[k] = at;
  }
  next[key] = now;
  await chrome.storage.session.set({ [KEY_RECENT]: next });
}

/**
 * 记一次"这次别接管"：用户在右键菜单里选了浏览器下载，紧接着浏览器会触发
 * downloads.onCreated；用一次性名单让那一条直接放行，不转发也不取消。
 */
export async function addBypass(key) {
  if (!key) return;
  const now = Date.now();
  const obj = await chrome.storage.session.get(KEY_BYPASS);
  const map = {};
  for (const [k, at] of Object.entries((obj && obj[KEY_BYPASS]) || {})) {
    if (now - at < BYPASS_TTL_MS) map[k] = at;
  }
  map[key] = now;
  await chrome.storage.session.set({ [KEY_BYPASS]: map });
}

/** 命中即消费（删掉），避免同一条链接后续的手动下载也被永久放行。 */
export async function consumeBypass(key) {
  if (!key) return false;
  const obj = await chrome.storage.session.get(KEY_BYPASS);
  const map = (obj && obj[KEY_BYPASS]) || {};
  const at = map[key];
  if (!at) return false;
  delete map[key];
  await chrome.storage.session.set({ [KEY_BYPASS]: map });
  return Date.now() - at < BYPASS_TTL_MS;
}

/* ---------------- 「本网站不接管」名单（持久，storage.local） ---------------- */

/** 站点键 → 加入时间。键由 logic.siteKeyOf 归一化（小写、去 www.）。 */
export async function siteBypassList() {
  const obj = await chrome.storage.local.get(KEY_SITE_BYPASS);
  return (obj && obj[KEY_SITE_BYPASS]) || {};
}

export async function setSiteBypass(site, bypassed) {
  if (!site) return {};
  const map = await siteBypassList();
  if (bypassed) map[site] = Date.now();
  else delete map[site];
  await chrome.storage.local.set({ [KEY_SITE_BYPASS]: map });
  return map;
}

/* ---------------- 被扩展暂停过的下载（SW 被终止后的恢复依据，storage.session） ---------------- */

export async function markPausedByCapture(id) {
  if (typeof id !== 'number') return;
  try {
    const obj = await chrome.storage.session.get(KEY_PAUSED_BY_CAPTURE);
    const list = Array.isArray(obj && obj[KEY_PAUSED_BY_CAPTURE]) ? obj[KEY_PAUSED_BY_CAPTURE].slice() : [];
    if (!list.includes(id)) list.push(id);
    await chrome.storage.session.set({ [KEY_PAUSED_BY_CAPTURE]: list });
  } catch { /* 忽略 */ }
}

export async function clearPausedByCapture(id) {
  if (typeof id !== 'number') return;
  try {
    const obj = await chrome.storage.session.get(KEY_PAUSED_BY_CAPTURE);
    const list = Array.isArray(obj && obj[KEY_PAUSED_BY_CAPTURE]) ? obj[KEY_PAUSED_BY_CAPTURE] : [];
    if (!list.includes(id)) return;
    const next = list.filter((x) => x !== id);
    if (next.length > 0) await chrome.storage.session.set({ [KEY_PAUSED_BY_CAPTURE]: next });
    else await chrome.storage.session.remove(KEY_PAUSED_BY_CAPTURE);
  } catch { /* 忽略 */ }
}

export async function listPausedByCapture() {
  try {
    const obj = await chrome.storage.session.get(KEY_PAUSED_BY_CAPTURE);
    return Array.isArray(obj && obj[KEY_PAUSED_BY_CAPTURE]) ? obj[KEY_PAUSED_BY_CAPTURE].slice() : [];
  } catch {
    return [];
  }
}

export function defaultsForUi() {
  return defaults();
}
