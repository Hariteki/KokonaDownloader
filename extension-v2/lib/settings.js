/** 设置的读写与会话起点。唯一使用 chrome.storage 的地方（logic.js 保持纯函数）。 */

import { normalizeSettings, defaults } from './logic.js';

const KEY_SETTINGS = 'settings';
const KEY_SESSION_START = 'sessionStartMs';
const KEY_RECENT = 'recentForwards';
const KEY_BYPASS = 'bypassOnce';
const KEY_SITE_BYPASS = 'siteBypass';
const KEY_PAUSED_DOWNLOADS = 'pausedByCapture';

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

/* ---------------- 接管中的浏览器下载（SW 重启后继续收尾） ---------------- */

const RECENT_WINDOW_MS = 5 * 60 * 1000;
let captureWrites = Promise.resolve();

function pendingMap(data) {
  const saved = data[KEY_PAUSED_DOWNLOADS];
  // 旧版只记暂停 ID。已转发但还没清理的下载需要继续取消。
  if (Array.isArray(saved)) {
    return Object.fromEntries(saved.map((id) => [id, data[KEY_RECENT]?.['download:' + id] ? 'cancel' : 'resume']));
  }
  return { ...saved };
}

export async function pendingDownloads() {
  return pendingMap(await chrome.storage.session.get([KEY_PAUSED_DOWNLOADS, KEY_RECENT]));
}

/**
 * 暂停前登记 resume；客户端接单后改为 cancel；收尾成功才删除。
 * 同一 SW 内串行读改写，防止并发下载互相覆盖。只按下载 ID 防回放，不拦同 URL 的新下载。
 */
export function setDownloadAction(id, action) {
  const write = captureWrites.then(async () => {
    if (!Number.isInteger(id)) return false;
    const data = await chrome.storage.session.get([KEY_PAUSED_DOWNLOADS, KEY_RECENT]);
    const pending = pendingMap(data);
    const recent = data[KEY_RECENT] || {};
    const key = 'download:' + id;
    const now = Date.now();
    const patch = { [KEY_PAUSED_DOWNLOADS]: pending };
    if (action === 'resume') {
      if (id in pending || now - recent[key] < RECENT_WINDOW_MS) return false;
      pending[id] = 'resume';
    } else if (action === 'cancel') {
      pending[id] = 'cancel';
      const kept = Object.fromEntries(Object.entries(recent).filter(([, at]) => now - at < RECENT_WINDOW_MS));
      kept[key] = now;
      patch[KEY_RECENT] = kept;
    } else {
      delete pending[id];
      if (!Object.keys(pending).length) {
        await chrome.storage.session.remove(KEY_PAUSED_DOWNLOADS);
        return true;
      }
    }
    await chrome.storage.session.set(patch);
    return true;
  });
  captureWrites = write.catch(() => {});
  return write;
}

export function defaultsForUi() {
  return defaults();
}
