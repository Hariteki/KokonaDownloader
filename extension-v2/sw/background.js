/**
 * Service Worker：只做事件路由与副作用（网络、存储、UI 反馈）。
 * 业务判定全部在 lib/logic.js（纯函数，可单测）。
 */

import {
  buildPayload, mapDownloadResponse, shouldCapture, normalizeSettings, urlKey, baseUrl,
  probeNotice, siteKeyOf, hostBelongsToSite, isDownloadSiteBypassed, matchingBypassSite,
  parseNativeConfig,
} from '../lib/logic.js';
import { ping, verifyKey, postDownload } from '../lib/api.js';
import { requestNativeConfig } from '../lib/native.js';
import {
  loadSettings, saveSettings, getSessionStart,
  addBypass, consumeBypass, siteBypassList, setSiteBypass,
  pendingDownloads, setDownloadAction,
} from '../lib/settings.js';
import { collectSession } from '../lib/cookies.js';
import { resolveAutoCapture, invalidateInterceptCache, writeIntercept, reconcileIntercept, peekInterceptCache } from '../lib/intercept.js';
import { syncForceAttachment } from '../lib/dnr.js';
import { probeRangeSupport } from '../lib/probe.js';

const MENU_DOWNLOAD = 'kokona-download';
const MENU_BROWSER = 'kokona-browser';
const MENU_PAGE = 'kokona-download-page';
/** 「下载本页链接」转发并发度：逐个串行时 50 个链接要等 50 次 Cookie 查询 + POST 往返。 */
const PAGE_LINK_CONCURRENCY = 6;

/** 正在转发中的键（内存锁，挡同一 SW 内的并发重复项）。 */
const inFlight = new Map();

/** 自动配对节流：客户端离线时每次刷新徽章都会拉起宿主进程，30 秒内只试一次。 */
let lastNativePairAt = 0;
const NATIVE_PAIR_INTERVAL_MS = 30 * 1000;

/* ---------------- 生命周期 ---------------- */

chrome.runtime.onInstalled.addListener(async (details) => {
  await setupMenus();
  await getSessionStart();
  await syncForceAttachment({ force: true });
  await refreshBadge();
  if (details && details.reason === 'install') {
    chrome.tabs.create({ url: chrome.runtime.getURL('ui/welcome.html') });
  }
});

chrome.runtime.onStartup.addListener(async () => {
  await setupMenus();
  await syncForceAttachment({ force: true });
  await refreshBadge();
});

/* ---------------- 右键菜单 ---------------- */

async function setupMenus() {
  try {
    await chrome.contextMenus.removeAll();
    chrome.contextMenus.create({
      id: MENU_DOWNLOAD,
      title: '海兔下载',
      contexts: ['link', 'image', 'audio', 'video'],
    });
    chrome.contextMenus.create({
      id: MENU_BROWSER,
      title: '浏览器下载',
      contexts: ['link', 'image', 'audio', 'video'],
    });
    chrome.contextMenus.create({
      id: MENU_PAGE,
      title: '下载本页链接',
      contexts: ['page', 'selection'],
    });
  } catch { /* 菜单重复创建时忽略 */ }
}

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId === MENU_DOWNLOAD) {
    const url = info.linkUrl || info.srcUrl;
    if (url) manualSend(url, tab && tab.url);
  } else if (info.menuItemId === MENU_BROWSER) {
    const url = info.linkUrl || info.srcUrl;
    if (url) browserDownload(url);
  } else if (info.menuItemId === MENU_PAGE) {
    collectPageLinks(tab);
  }
});

/**
 * 「不接管」：先把这个链接记入一次性放行名单，再交给浏览器下载。
 * 必须"先记再下"——onCreated 可能同步于 download() 的 Promise 之前到达。
 */
async function browserDownload(url) {
  const key = urlKey(url);
  await addBypass(key);
  try {
    await chrome.downloads.download({ url, conflictAction: 'uniquify' });
  } catch (e) {
    await consumeBypass(key);
    notify('海兔下载器', '浏览器无法下载该链接：' + (e && e.message ? e.message : e));
  }
}

/** 右键手动发送：不判定 autoCapture，用户点了就是要下。 */
async function manualSend(url, referrer) {
  const settings = await loadSettings();
  const session = await collectSession(url);
  const payload = buildPayload({ url, referrer, session });
  try {
    const { status, body } = await postDownload(baseUrl(settings), settings.secret, payload);
    const mapped = mapDownloadResponse(status, body);
    if (!mapped.ok) {
      notify('海兔下载器', mapped.message);
      await refreshBadge();
      return mapped;
    }
    if (mapped.duplicate) notify('海兔下载器', '客户端已有该任务，无需重复添加');
    return mapped;
  } catch (e) {
    await handleOffline(e);
    return { ok: false, code: 'offline', message: e.message };
  }
}

/** 「下载本页所有链接」：activeTab 授权后按需注入收集器（不常驻 content script）。 */
async function collectPageLinks(tab) {
  if (!tab || !tab.id) return;
  let urls = [];
  try {
    const [result] = await chrome.scripting.executeScript({
      target: { tabId: tab.id, allFrames: false },
      func: () => Array.from(document.querySelectorAll('a[href]'))
        .map((a) => a.href)
        .filter((h) => /^https?:|^ftp:/i.test(h)),
    });
    urls = Array.from(new Set((result && result.result) || []));
  } catch (e) {
    notify('海兔下载器', '无法读取该页面链接：' + (e && e.message ? e.message : e));
    return;
  }
  if (urls.length === 0) {
    notify('海兔下载器', '本页没有可下载的链接');
    return;
  }
  const settings = await loadSettings();
  const pageSite = siteKeyOf(tab.url || '');
  let ok = 0;
  const batch = urls.slice(0, 50);
  let next = 0;
  const worker = async () => {
    while (next < batch.length) {
      const url = batch[next++];
      try {
        // 批量下载页面链接时只对与当前页面同站的链接读取 Cookie，避免被页面上的任意第三方链接
        // 诱导采集其他站点的登录态；跨站链接仍可下载，只是不带 Cookie
        const linkSite = siteKeyOf(url);
        const withCookies = !!(pageSite && linkSite && hostBelongsToSite(linkSite, pageSite));
        const session = await collectSession(url, { withCookies });
        const payload = buildPayload({ url, referrer: tab.url, session });
        const { status, body } = await postDownload(baseUrl(settings), settings.secret, payload);
        if (mapDownloadResponse(status, body).ok) ok++;
      } catch { /* 单条失败不影响其余 */ }
    }
  };
  // 固定并发池：控制对扩展 API 与本地客户端的压力，同时把 50 条的串行等待压成并行。
  await Promise.all(Array.from({ length: Math.min(PAGE_LINK_CONCURRENCY, batch.length) }, worker));
  notify('海兔下载器', `已发送 ${ok} / ${urls.length} 个链接`);
}

/* ---------------- 自动接管 ---------------- */

chrome.downloads.onCreated.addListener((item) => {
  // 必须异步处理：onCreated 无法返回值拦截，拦截靠 cancel+erase
  handleCreated(item).catch(() => { });
});

async function handleCreated(item) {
  if (!item || !item.url) return;

  // 自己发起的请求不接管
  if (item.byExtensionId && item.byExtensionId === chrome.runtime.id) {
    // 自己发起的下载也要消费放行记录，避免同一链接的下一次点击被跳过。
    await consumeBypass(urlKey(item.url));
    return;
  }

  const settings = await loadSettings();
  const sessionStart = await getSessionStart();

  // 用户把当前网站列入了「本网站不接管」：整站放行（含子域），不探测也不转发
  if (isDownloadSiteBypassed(item, await siteBypassList())) return;

  // 先做纯本地判定（不查客户端）：URL 能不能接、是不是历史回放
  if (!shouldCapture(item, { ...settings, autoCapture: true }, sessionStart)) return;

  // 用户右键选了「用浏览器下载（不接管）」：一次性放行，既不转发也不取消
  if (await consumeBypass(urlKey(item.url))) return;

  // 客户端明确关着拦截：根本不碰浏览器下载（缓存为空时才需要后面再问）
  const cachedIntercept = await peekInterceptCache();
  if (cachedIntercept && cachedIntercept.enabled === false) return;

  // 同一个 onCreated 可能回放，先认领 ID，再暂停浏览器。
  if (!(await setDownloadAction(item.id, 'resume'))) return;
  if (!(await pauseDownload(item.id))) {
    await setDownloadAction(item.id, null);
    return;
  }

  // 内存中按完整地址合并请求，避免不同地址误用同一份接单结果。
  const key = item.url.split('#', 1)[0];
  let ownsLock = false;
  try {
    // 小文件可能已完成；用户自行恢复的下载也不再接管。
    if (!(await isPaused(item.id))) {
      await setDownloadAction(item.id, null);
      return;
    }
    const intercept = await resolveAutoCapture(settings);
    if (!intercept.enabled) {
      await resumeDownload(item.id);
      return;
    }

    // 并发点击同一链接只转发一次。等到客户端确认接单，才能取消其他浏览器下载。
    if (!inFlight.has(key)) {
      inFlight.set(key, forwardDownload(item, settings));
      ownsLock = true;
    }
    const mapped = await inFlight.get(key);
    if (!mapped.ok) {
      const resumed = await resumeDownload(item.id);
      notify('海兔下载器', resumed ? mapped.message : '无法恢复浏览器下载，请检查下载状态');
      if (mapped.code !== 'no-range') await refreshBadge();
      return;
    }
    await cancelAndErase(item.id);
  } catch (e) {
    const resumed = await resumeDownload(item.id);
    await handleOffline(e, resumed);
  } finally {
    if (ownsLock) inFlight.delete(key);
  }
}

async function forwardDownload(item, settings) {
  const session = await collectSession(item.url);
  const verdict = await probeRangeSupport(item.url);
  if (verdict === 'no') return { ok: false, code: 'no-range', message: probeNotice(verdict) };
  const payload = buildPayload({ url: item.url, referrer: item.referrer, session });
  const { status, body } = await postDownload(baseUrl(settings), settings.secret, payload);
  return mapDownloadResponse(status, body);
}

async function pauseDownload(id) {
  try { await chrome.downloads.pause(id); return true; } catch { return false; }
}

async function resumeDownload(id) {
  try {
    await chrome.downloads.resume(id);
    await setDownloadAction(id, null);
    return true;
  } catch { return false; }
}

async function isPaused(id) {
  const [item] = await chrome.downloads.search({ id });
  return item?.state === 'in_progress' && item.paused;
}

async function cancelAndErase(id, retry = false) {
  // 接单后绝不回到恢复分支。查询或取消失败时，下次唤醒继续取消。
  if (!retry) {
    try { await setDownloadAction(id, 'cancel'); }
    catch {
      // 存储异常时仍尝试取消，并尽量清掉旧的恢复指令。
      try { await setDownloadAction(id, null); } catch { /* 存储不可用 */ }
    }
  }
  try {
    if (await isPaused(id)) {
      await chrome.downloads.cancel(id);
      // 查询与取消之间也可能完成，清理时再按状态过滤。
      try { await chrome.downloads.erase({ id, state: 'interrupted' }); } catch { /* 仅保留历史 */ }
    }
  } catch {
    if (!retry) notify('海兔下载器', '客户端已接单，未能取消浏览器下载，请检查下载状态');
    return;
  }
  try { await setDownloadAction(id, null); } catch { /* 下次唤醒时复查 */ }
}

async function recoverPausedDownloads() {
  const pending = await pendingDownloads();
  for (const [key, action] of Object.entries(pending)) {
    const id = Number(key);
    if (!Number.isInteger(id)) continue;
    if (action === 'cancel') {
      await cancelAndErase(id, true);
      continue;
    }
    try {
      if (await isPaused(id)) await chrome.downloads.resume(id);
      await setDownloadAction(id, null);
    } catch { /* 恢复失败，保留记录供下次唤醒重试 */ }
  }
}

/* ---------------- 状态与通知 ---------------- */

async function handleOffline(e, browserRunning = false) {
  const hint = browserRunning ? '浏览器会继续下载。' : '请检查下载状态后重试。';
  notify('海兔客户端未运行', hint);
  await setBadge('off', e && e.code === 'unauthorized' ? '密钥错误' : '未连接');
}

/**
 * 自动配对：向本机消息宿主（桌面客户端注册）索取回环地址与密钥，校验后落盘。
 * 客户端没在运行也能拿到配置（宿主直接读 settings.json），等客户端上线即可连上。
 * @returns {Promise<{ok:boolean, code:string}>}
 */
async function autoPair({ force = false } = {}) {
  if (!force && Date.now() - lastNativePairAt < NATIVE_PAIR_INTERVAL_MS) {
    return { ok: false, code: 'throttled' };
  }
  lastNativePairAt = Date.now();
  const res = await requestNativeConfig();
  if (!res.ok) return { ok: false, code: res.code };
  const cfg = parseNativeConfig(res.response);
  if (!cfg) return { ok: false, code: 'bad-config' };
  try {
    await ping(baseUrl(cfg));
  } catch {
    await saveSettings(cfg);
    return { ok: true, code: 'saved-offline' };
  }
  try {
    await verifyKey(baseUrl(cfg), cfg.secret);
  } catch (e) {
    return { ok: false, code: (e && e.code) || 'verify-failed' };
  }
  await saveSettings(cfg);
  return { ok: true, code: 'paired' };
}

/**
 * 客户端并发闸门满时对任何请求回 503：这表示「进程在跑，只是眼下忙」，
 * 与「没装 / 没开」（连接层直接失败）是两件事，提示必须分开，否则会吓用户去重装/启动。
 */
function isBusyError(e) {
  return !!e && (e.code === 'busy' || e.status === 503);
}

async function refreshBadge() {
  let settings = await loadSettings();
  let online = true;
  let busy = false;
  try {
    await ping(baseUrl(settings));
  } catch (e) {
    if (isBusyError(e)) busy = true;
    else online = false;
  }

  // 忙：客户端在线，只是闸门满。既不提示「未运行」，也不白跑一次自动配对（它必然也拿不到响应）
  if (busy) {
    await setBadge('busy', '客户端正忙（并发请求已满）');
    // 忙时无法校验密钥，但报 keyValid=false 会让 popup/options 误报「密钥错误」，故沿用在线口径
    return { online: true, keyValid: true };
  }

  // 未配对 / 客户端连不上（可能是端口变了）：向本机宿主自动索取配对信息
  if (!online || !settings.secret) {
    const r = await autoPair();
    if (r.ok) {
      settings = await loadSettings();
      try { await ping(baseUrl(settings)); online = true; } catch { online = false; }
    }
  }
  if (!online) {
    await setBadge('off', '客户端未运行');
    return { online: false, keyValid: false };
  }

  let keyErr = null;
  try {
    await verifyKey(baseUrl(settings), settings.secret);
  } catch (e) {
    keyErr = e;
  }
  if (keyErr) {
    // 密钥失效（客户端重置过密钥等）：自动重取一次配置再验
    const r = await autoPair();
    if (r.ok) {
      settings = await loadSettings();
      try { await verifyKey(baseUrl(settings), settings.secret); keyErr = null; }
      catch (e) { keyErr = e; }
    }
  }
  if (keyErr) {
    await setBadge('err', keyErr.code === 'unauthorized' ? '密钥错误' : '连接异常');
    return { online: true, keyValid: false };
  }

  // 上线了：把离线时点过的接管开关追平到客户端，再据此点亮徽章
  await reconcileIntercept(settings);
  const it = await resolveAutoCapture(settings);
  await setBadge(it.enabled ? 'on' : 'paused', it.enabled ? undefined : '自动接管已关');
  return { online: true, keyValid: true };
}

/**
 * 徽章把"接管是否开着"也表达出来：
 *  - on     绿点空文：已连接、接管开（正常工作态）
 *  - paused 琥珀 "II"：已连接但接管关 —— 一眼能看出"现在不会自动接"
 *  - off    灰 "OFF"：客户端未运行
 *  - busy   琥珀 "!"：客户端在跑但并发闸门满（不是没装/没开）
 *  - err    红 "!"：密钥错 / 连接异常
 */
async function setBadge(state, title) {
  const text = { on: '', paused: 'II', off: 'OFF', err: '!', busy: '!' }[state] || '';
  const color = state === 'err' ? '#C42B1C'
    : state === 'paused' || state === 'busy' ? '#C77B2A'
      : state === 'on' ? '#4CC27A' : '#8A8A8A';
  try {
    await chrome.action.setBadgeText({ text });
    await chrome.action.setBadgeBackgroundColor({ color });
    await chrome.action.setTitle({ title: title ? `海兔下载器 · ${title}` : '海兔下载器' });
  } catch { /* 忽略 */ }
}

function notify(title, message) {
  try {
    chrome.notifications.create({
      type: 'basic',
      iconUrl: chrome.runtime.getURL('icons/icon128.png'),
      title,
      message,
    }, () => { void chrome.runtime.lastError; });
  } catch { /* 忽略 */ }
}

/* ---------------- 与 UI 通信 ---------------- */

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  (async () => {
    try {
      switch (msg && msg.type) {
        case 'get-status': {
          const status = await refreshBadge();
          const settings = await loadSettings();
          const intercept = await resolveAutoCapture(settings);
          const forceAttachment = await syncForceAttachment();
          // 站点访问权限在 manifest host_permissions 中默认授予；保留该字段与参考扩展 UI 协议一致
          sendResponse({ ok: true, settings, status, intercept, forceAttachment, hostAccess: true });
          break;
        }
        case 'request-host-access': {
          sendResponse({ ok: true });
          break;
        }
        case 'auto-pair': {
          const r = await autoPair({ force: true });
          const status = await refreshBadge();
          const settings = await loadSettings();
          sendResponse({ ok: r.ok, code: r.code, status, settings });
          break;
        }
        case 'save-settings': {
          const saved = await saveSettings(msg.patch || {});
          await invalidateInterceptCache();
          await syncForceAttachment({ force: true });
          const status = await refreshBadge();
          sendResponse({ ok: true, settings: saved, status });
          break;
        }
        case 'test-connection': {
          const s = normalizeSettings(Object.assign(await loadSettings(), msg.settings || {}));
          try { await ping(baseUrl(s)); } catch (e) {
            // 透传错误码与状态码：503（忙）与"连不上"对用户是不同的结论，不能一律报 offline
            sendResponse({ ok: false, code: (e && e.code) || 'offline', status: e && e.status });
            break;
          }
          try {
            await verifyKey(baseUrl(s), s.secret);
            sendResponse({ ok: true, code: 'ok' });
          } catch (e) {
            sendResponse({ ok: false, code: (e && e.code) || 'http' });
          }
          break;
        }
        case 'get-site-state': {
          const site = siteKeyOf(msg.url || '');
          const ruleSite = matchingBypassSite(site, await siteBypassList());
          sendResponse({ ok: true, site, ruleSite, bypassed: !!ruleSite });
          break;
        }
        case 'set-site-bypass': {
          const site = siteKeyOf(msg.url || '');
          if (!site) { sendResponse({ ok: false, code: 'no-site' }); break; }
          const bypassed = msg.bypassed === true;
          const target = bypassed ? site : msg.ruleSite || site;
          if (!bypassed) {
            // 只移除弹窗明确展示的那一项。若规则已变化，先刷新操作范围。
            const current = matchingBypassSite(site, await siteBypassList());
            if (current !== target) {
              sendResponse({ ok: false, code: 'rule-changed', site, ruleSite: current, bypassed: !!current });
              break;
            }
          }
          const map = await setSiteBypass(target, bypassed);
          await syncForceAttachment({ force: true });
          const ruleSite = matchingBypassSite(site, map);
          sendResponse({ ok: true, site, ruleSite, bypassed: !!ruleSite });
          break;
        }
        case 'toggle-intercept': {
          const settings = await loadSettings();
          const enabled = msg.enabled === true;
          const r = await writeIntercept(settings, enabled);
          // 接管开关变化要同步 DNR：关闭后不能继续强制浏览器下载（EXT-M5）
          await syncForceAttachment({ force: true });
          const status = await refreshBadge();
          sendResponse({ ok: true, enabled: r.enabled, source: r.source, status });
          break;
        }
        case 'manual-download': {
          const r = await manualSend(msg.url, msg.referrer);
          sendResponse(r);
          break;
        }
        default:
          sendResponse({ ok: false, code: 'unknown' });
      }
    } catch (e) {
      sendResponse({ ok: false, code: 'internal', message: String(e && e.message ? e.message : e) });
    }
  })();
  return true; // 异步响应
});

// SW 每次启动都检查一次：上次被扩展暂停却没来得及收尾的浏览器下载需要恢复（EXT-M2）
recoverPausedDownloads().catch(() => { });
