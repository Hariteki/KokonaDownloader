/**
 * SW 级联调测试：加载**真实的** sw/background.js，用假 chrome.* 触发事件，
 * 用一个**真实的 HTTP 服务**充当客户端 API，断言实际发出的请求。
 * 这一层覆盖"逻辑 + 网络 + 事件注册"，不依赖浏览器。
 */

import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { readFileSync } from 'node:fs';
import { makeChrome } from './fake-chrome.mjs';
import { pendingDownloads, setDownloadAction } from '../lib/settings.js';
import { __resetForceAttachmentCache } from '../lib/dnr.js';
import { FORCE_ATTACHMENT_EXTENSIONS, FORCE_ATTACHMENT_RULE_IDS, describeForceAttachment } from '../lib/force-attachment.js';

/** 起一个假客户端：记录请求，按配置返回状态码。 */
async function startStub(opts = {}) {
  const requests = [];
  let settingsCalls = 0;
  let mode = opts.mode || 'ok';
  let intercept = opts.intercept !== false;   // 客户端侧的"是否接管"，可被 POST /api/settings 改写
  let patchCalls = 0;
  let activeDownloads = 0;
  let peakDownloads = 0;
  const server = http.createServer((req, res) => {
    let body = '';
    req.on('data', (c) => { body += c; });
    req.on('end', () => {
      const entry = { method: req.method, url: req.url, headers: req.headers, body };
      requests.push(entry);

      // 本机"文件主机"：默认兑现 Range（206）；rangeSupport=false 时假装不支持（200 整份返回）
      if (req.url.startsWith('/file/')) {
        if (req.headers.range && opts.rangeSupport !== false) {
          res.writeHead(206, {
            'Content-Type': 'application/octet-stream',
            'Content-Range': 'bytes 0-1/4',
            'Content-Length': '2',
          });
          return res.end('ab');
        }
        res.writeHead(200, { 'Content-Type': 'application/octet-stream', 'Content-Length': '4' });
        return res.end('abcd');
      }

      const send = (code, obj) => {
        res.writeHead(code, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify(obj));
      };

      // pingStatus 让"探活被拒"可配置：客户端并发闸门满时对任何非 OPTIONS 请求回 503
      if (req.url === '/api/ping') {
        if (opts.pingStatus) return send(opts.pingStatus, { ok: false, error: opts.pingStatus === 503 ? 'busy' : 'err' });
        return send(200, { ok: true, version: '9.9.9' });
      }
      if (req.url === '/api/stats') {
        if (opts.secret) {
          const okSecret = req.headers['x-kokona-secret'] === opts.secret;
          return send(okSecret ? 200 : 401, okSecret ? { ok: true } : { ok: false });
        }
        const role = mode === 'unauthorized' ? 401 : 200;
        return send(role, role === 200 ? { ok: true } : { ok: false });
      }
      if (req.url === '/api/settings') {
        if (req.method === 'POST') {
          patchCalls += 1;
          if (opts.rejectPatch) return send(503, { ok: false });
          try { intercept = JSON.parse(body || '{}').interceptBrowserDownloads === true; } catch { }
          return send(200, { ok: true });
        }
        settingsCalls += 1;
        return send(200, { interceptBrowserDownloads: intercept });
      }
      if (req.url === '/api/download') {
        if (mode === 'unauthorized') return send(401, { ok: false });
        if (mode === 'busy') return send(423, { ok: false });
        if (mode === 'server-error') return send(500, { ok: false });
        const reply = () => send(opts.duplicate ? 409 : 200, { ok: true, gid: 'g-' + requests.length, duplicate: !!opts.duplicate });
        if (opts.downloadDelayMs > 0) {
          activeDownloads += 1;
          peakDownloads = Math.max(peakDownloads, activeDownloads);
          setTimeout(() => { activeDownloads -= 1; reply(); }, opts.downloadDelayMs);
          return;
        }
        return reply();
      }
      send(404, { ok: false });
    });
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const port = server.address().port;
  return {
    port,
    requests,
    setMode: (m) => { mode = m; },
    downloads: () => requests.filter((r) => r.url === '/api/download'),
    peakDownloads: () => peakDownloads,
    settingsCalls: () => settingsCalls,
    patchCalls: () => patchCalls,
    currentIntercept: () => intercept,
    close: () => new Promise((r) => { try { server.closeAllConnections?.(); } catch { } server.close(r); }),
  };
}

let seq = 0;
/** 每个用例一份干净的 SW：新 chrome 对象 + 唯一 import URL（绕开 ESM 缓存）。 */
async function bootWorker(chromeObj) {
  globalThis.chrome = chromeObj;
  seq += 1;
  return import('../sw/background.js?case=' + seq);
}

const wait = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitFor(predicate, timeoutMs = 3000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (predicate()) return true;
    await wait(20);
  }
  return false;
}

function makeDownloadItem(overrides = {}) {
  return Object.assign({
    id: 42,
    url: 'https://example.com/a.zip',
    state: 'in_progress',
    filename: '',
    referrer: 'https://example.com/page',
    startTime: new Date().toISOString(),
  }, overrides);
}

/** 指向假「文件主机」的下载地址：接管链路要用它，这样 Range 探测结果是确定的。 */
function fileUrl(stub, name) {
  return `http://127.0.0.1:${stub.port}/file/${name}`;
}

function bootChrome(stub, extra = {}) {
  return makeChrome(Object.assign({
    local: { settings: { host: '127.0.0.1', port: stub.port, secret: 's3cret', autoCapture: true } },
    cookies: [{ name: 'sid', value: 'abc123' }, { name: 'uid', value: '1' }],
  }, extra));
}

test('自动接管：带上 Cookie/UA 转发，并取消浏览器下载', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    const url = fileUrl(stub, 'a.zip');
    chrome.downloads.onCreated.__fire(makeDownloadItem({ url }));

    assert.equal(await waitFor(() => stub.downloads().length === 1), true, '没有发出 /api/download');

    const req = stub.downloads()[0];
    assert.equal(req.method, 'POST');
    assert.equal(req.headers['x-kokona-secret'], 's3cret');
    const payload = JSON.parse(req.body);
    assert.deepEqual(payload.urls, [url]);
    assert.equal(payload.referer, 'https://example.com/page');
    assert.equal('filename' in payload, false, '不该猜文件名');
    assert.deepEqual(payload.headers.filter((h) => h.startsWith('Cookie: ')), ['Cookie: sid=abc123; uid=1']);
    assert.equal(payload.headers.some((h) => h.startsWith('User-Agent: ')), true);

    assert.equal(await waitFor(() => chrome.__callsOf('downloads.cancel').length === 1), true, '没有取消浏览器下载');
    assert.equal(chrome.__callsOf('downloads.erase').length, 1);
    assert.equal(chrome.__callsOf('downloads.pause').length, 1, '接管前应先暂停浏览器下载');
  } finally {
    await stub.close();
  }
});

test('失败不取消浏览器下载：401 与离线都要保留原生下载', async () => {
  const stub = await startStub({ mode: 'unauthorized' });
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ url: fileUrl(stub, '401.zip') }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true);
    await wait(100);
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0, '失败时绝不能取消浏览器下载');
    assert.equal(chrome.__callsOf('downloads.pause').length, 1);
    assert.equal(chrome.__callsOf('downloads.resume').length, 1, '失败时应恢复暂停的下载');
    assert.equal(chrome.__callsOf('notifications.create').length >= 1, true);
  } finally {
    await stub.close();
  }

  // 离线：端口关掉再触发
  const chrome2 = bootChrome(stub); // stub 已关闭，端口不可达
  await bootWorker(chrome2);
  chrome2.downloads.onCreated.__fire(makeDownloadItem({ url: fileUrl(stub, 'offline.zip') }));
  await wait(400);
  assert.equal(chrome2.__callsOf('downloads.cancel').length, 0);
  const notes = chrome2.__callsOf('notifications.create');
  assert.equal(notes.length >= 1, true);
  assert.match(notes[0].args[0].title, /未运行/);
});

test('并发重复项只转发一次', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    const item = makeDownloadItem({ id: 1, url: fileUrl(stub, 'dup.zip') });
    chrome.downloads.onCreated.__fire({ ...item });
    chrome.downloads.onCreated.__fire({ ...item, id: 2 });
    assert.equal(await waitFor(() => stub.downloads().length >= 1), true);
    await wait(200);
    assert.equal(stub.downloads().length, 1, '同一链接被转发了多次');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 2, '两个下载项都应被取消');
  } finally {
    await stub.close();
  }
});

test('SW 重启只忽略相同 ID 的回放，同 URL 新下载仍交由客户端判重', async () => {
  const stub = await startStub();
  const url = fileUrl(stub, 'keep.zip');
  try {
    const first = bootChrome(stub);
    await bootWorker(first);
    first.downloads.onCreated.__fire(makeDownloadItem({ id: 11, url }));
    assert.equal(await waitFor(() => first.__callsOf('downloads.erase').length === 1), true);

    const restarted = bootChrome(stub, { session: first.storage.session.data });
    await bootWorker(restarted);
    restarted.downloads.onCreated.__fire(makeDownloadItem({ id: 11, url }));
    restarted.downloads.onCreated.__fire(makeDownloadItem({ id: 12, url }));
    assert.equal(await waitFor(() => restarted.__callsOf('downloads.erase').length === 1), true);
    assert.equal(stub.downloads().length, 2);
    assert.deepEqual(restarted.__callsOf('downloads.pause').map((c) => c.args[0]), [12]);
    assert.deepEqual(restarted.__callsOf('downloads.cancel').map((c) => c.args[0]), [12]);
  } finally {
    await stub.close();
  }
});

test('成功接管后客户端退出，重试同 URL 时保留浏览器下载', async () => {
  const stub = await startStub();
  const url = fileUrl(stub, 'again.zip');
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 21, url }));
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.erase').length === 1), true);
  } finally {
    await stub.close();
  }
  chrome.__reset();
  chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 22, url }));
  assert.equal(await waitFor(() => chrome.__callsOf('downloads.resume').length === 1), true);
  assert.equal(chrome.__callsOf('downloads.cancel').length, 0);
  assert.equal(chrome.__callsOf('downloads.erase').length, 0);
});

test('历史回放不接管（已完成 / 早于会话起点）', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 21, state: 'complete' }));
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 23, startTime: '2020-01-01T00:00:00Z' }));
    await wait(400);
    assert.equal(stub.downloads().length, 0, '历史项不该被接管');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0, '历史项也不该被取消');
  } finally {
    await stub.close();
  }
});

test('关闭自动接管（客户端口径）后不拦截，但右键手动发送仍然可用', async () => {
  const stub = await startStub({ intercept: false });
  const chrome = bootChrome(stub, {
    local: { settings: { host: '127.0.0.1', port: stub.port, secret: 's3cret', autoCapture: false } },
  });
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 31 }));
    await wait(300);
    assert.equal(stub.downloads().length, 0, '客户端关闭拦截时不该自动接管');

    // 手动发送：走 runtime.onMessage
    const sent = await new Promise((resolve) => {
      chrome.runtime.onMessage.__fire(
        { type: 'manual-download', url: 'https://example.com/manual.zip', referrer: 'https://example.com/p' },
        {},
        resolve,
      );
    });
    assert.equal(sent.ok, true);
    assert.equal(stub.downloads().length, 1);
    const payload = JSON.parse(stub.downloads()[0].body);
    assert.deepEqual(payload.urls, ['https://example.com/manual.zip']);
  } finally {
    await stub.close();
  }
});

test('右键菜单创建三个入口（下载 / 不接管 / 页面级）', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    chrome.runtime.onInstalled.__fire({ reason: 'install' });
    await wait(150);
    const created = chrome.__callsOf('menus.create').map((c) => c.args[0]);
    assert.equal(created.length, 3);
    assert.deepEqual(created[0].contexts, ['link', 'image', 'audio', 'video']);
    assert.equal(created[0].title, '海兔下载');
    assert.equal(created[1].id, 'kokona-browser');
    assert.equal(created[1].title, '浏览器下载');
    assert.deepEqual(created[1].contexts, ['link', 'image', 'audio', 'video']);
    assert.equal(created[2].contexts.includes('page'), true);
    assert.equal(created[2].title, '下载本页链接');
    // 安装后应打开引导页
    assert.equal(chrome.__callsOf('tabs.create').length, 1);
  } finally {
    await stub.close();
  }
});

test('已带建议文件名的新下载仍要接管（filename 不能当回放证据）', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({
      id: 51,
      url: fileUrl(stub, 'named.zip'),
      filename: 'C:////Users////x////Downloads////named.zip',
    }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true, '带文件名的正常下载被误杀了');
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.cancel').length === 1), true);
  } finally {
    await stub.close();
  }
});

test('拦截开关以客户端为准：客户端关闭时不接管', async () => {
  const stub = await startStub({ intercept: false });
  const chrome = bootChrome(stub);           // 本地 autoCapture=true
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 61, url: 'https://example.com/c1.zip' }));
    await wait(600);
    assert.equal(stub.settingsCalls() >= 1, true, '应该向客户端查询过设置');
    assert.equal(stub.downloads().length, 0, '客户端说关闭，扩展仍接管了');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0, '不该取消浏览器下载');
  } finally {
    await stub.close();
  }
});

test('本地关闭但客户端开启：仍按客户端接管', async () => {
  const stub = await startStub({ intercept: true });
  const chrome = bootChrome(stub, {
    local: { settings: { host: '127.0.0.1', port: stub.port, secret: 's3cret', autoCapture: false } },
  });
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 62, url: fileUrl(stub, 'c2.zip') }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true, '客户端说开启，却没有接管');
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.cancel').length === 1), true);
  } finally {
    await stub.close();
  }
});

test('设置查询有缓存：连续下载只查一次', async () => {
  const stub = await startStub({ intercept: true });
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 63, url: fileUrl(stub, 'k1.zip') }));
    await waitFor(() => stub.downloads().length === 1);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 64, url: fileUrl(stub, 'k2.zip') }));
    await waitFor(() => stub.downloads().length === 2);
    assert.equal(stub.settingsCalls(), 1, `设置被查询了 ${stub.settingsCalls()} 次，缓存没生效`);
  } finally {
    await stub.close();
  }
});

test('客户端不可达：退回本地设置，且不取消浏览器下载', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  await bootWorker(chrome);
  await stub.close();   // 先关掉，制造离线

  chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 65, url: fileUrl(stub, 'off.zip') }));
  await wait(800);
  assert.equal(chrome.__callsOf('downloads.cancel').length, 0, '离线时绝不能取消浏览器下载');
  const notes = chrome.__callsOf('notifications.create');
  assert.equal(notes.length >= 1, true);
});

test('409 视为已存在：取消浏览器下载但不提示失败', async () => {
  const stub = await startStub({ duplicate: true });
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 41, url: fileUrl(stub, 'dup409.zip') }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true);
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.cancel').length === 1), true);
  } finally {
    await stub.close();
  }
});

/* ---------------- 不支持分段的链接 / 「不接管」菜单 ---------------- */

test('服务器忽略 Range（200）时不接管，保留浏览器下载并提示', async () => {
  const stub = await startStub({ rangeSupport: false });
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 71, url: fileUrl(stub, 'norange.zip') }));
    await wait(500);
    assert.equal(stub.downloads().length, 0, '不支持分段的链接不该转发给客户端');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0, '必须保留浏览器自己的下载');
    assert.equal(chrome.__callsOf('downloads.resume').length, 1, '不支持分段时应恢复浏览器下载');
    const notes = chrome.__callsOf('notifications.create');
    assert.equal(notes.length >= 1, true);
    assert.match(notes[0].args[0].message, /不支持多线程/);
  } finally {
    await stub.close();
  }
});

test('Range 探测无法判断时照常接管（不误伤）', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    // 端口 1 没人监听：探测失败 → unknown → 维持接管
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 72, url: 'http://127.0.0.1:1/unknown.zip' }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true, '探测失败时不该放弃接管');
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.cancel').length === 1), true);
  } finally {
    await stub.close();
  }
});

test('右键「用浏览器下载（不接管）」：交给浏览器且不转发', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    const url = fileUrl(stub, 'browser.zip');
    chrome.contextMenus.onClicked.__fire({ menuItemId: 'kokona-browser', linkUrl: url }, { url: 'https://example.com/p' });

    assert.equal(await waitFor(() => chrome.__callsOf('downloads.download').length === 1), true, '没有调用浏览器下载');
    assert.equal(chrome.__callsOf('downloads.download')[0].args[0].url, url);

    // 浏览器随后才会触发 onCreated：一次性放行，既不转发也不取消
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 81, url }));
    await wait(500);
    assert.equal(stub.downloads().length, 0, '「不接管」的链接被转发了');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0, '「不接管」的链接被取消了');
  } finally {
    await stub.close();
  }
});

test('「不接管」只放行一次：同链接的新下载仍会被接管', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    const url = fileUrl(stub, 'once.zip');
    chrome.contextMenus.onClicked.__fire({ menuItemId: 'kokona-browser', linkUrl: url }, { url: 'https://example.com/p' });
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.download').length === 1), true);

    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 82, url, byExtensionId: chrome.runtime.id }));
    await wait(400);
    assert.equal(stub.downloads().length, 0, '放行项被转发了');

    // 用户之后又下了一次同一个链接：这次应该正常接管
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 83, url }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true, '放行名单没有被消费掉');
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.cancel').length === 1), true);
  } finally {
    await stub.close();
  }
});

/* ---------------- 「本网站不接管」 ---------------- */

/** 向 SW 发一条消息并等响应（等价于 popup 的 chrome.runtime.sendMessage）。 */
function ask(chrome, msg) {
  return new Promise((resolve) => { chrome.runtime.onMessage.__fire(msg, {}, resolve); });
}

test('本网站不接管：referrer 命中整站（含子域）时不转发、不取消', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);

    // 用户在 www.example.com 的弹窗里点了「本网站不接管」
    const saved = await ask(chrome, { type: 'set-site-bypass', url: 'https://www.example.com/store', bypassed: true });
    assert.equal(saved.ok, true);
    assert.equal(saved.site, 'example.com');
    assert.equal(saved.bypassed, true);

    // 页面换成子域，文件在 CDN：referrer 命中就整站放行
    chrome.downloads.onCreated.__fire(makeDownloadItem({
      id: 91,
      url: fileUrl(stub, 'site.zip'),
      referrer: 'https://support.example.com/download',
    }));
    await wait(500);
    assert.equal(stub.downloads().length, 0, '整站放行的下载被转发了');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0, '整站放行的浏览器下载被取消了');

    // 同站点再下一次也一样
    chrome.downloads.onCreated.__fire(makeDownloadItem({
      id: 92,
      url: fileUrl(stub, 'site2.zip'),
      referrer: 'https://example.com/other',
    }));
    await wait(400);
    assert.equal(stub.downloads().length, 0);
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0);
  } finally {
    await stub.close();
  }
});

test('本网站不接管：恢复后立刻重新接管', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    await ask(chrome, { type: 'set-site-bypass', url: 'https://example.com/a', bypassed: true });
    const off = await ask(chrome, { type: 'get-site-state', url: 'https://example.com/b' });
    assert.equal(off.bypassed, true, '应该显示为已放行');

    const restored = await ask(chrome, { type: 'set-site-bypass', url: 'https://example.com/a', bypassed: false });
    assert.equal(restored.bypassed, false);

    chrome.downloads.onCreated.__fire(makeDownloadItem({
      id: 93,
      url: fileUrl(stub, 'restored.zip'),
      referrer: 'https://example.com/a',
    }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true, '恢复后没有重新接管');
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.cancel').length === 1), true);
  } finally {
    await stub.close();
  }
});

test('get-site-state 对无效页面返回空站点', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    const r = await ask(chrome, { type: 'get-site-state', url: 'chrome://extensions' });
    assert.equal(r.ok, true);
    assert.equal(r.site, '');
    assert.equal(r.bypassed, false);
    const bad = await ask(chrome, { type: 'set-site-bypass', url: 'chrome://extensions', bypassed: true });
    assert.equal(bad.ok, false);
    assert.equal(bad.code, 'no-site');
  } finally {
    await stub.close();
  }
});

/* ---------------- EXT-403：DNR 强制附件 ---------------- */

/** forceAttachment 开的本地设置（其余用默认）。 */
function bootChromeWithForce(stub, extra = {}) {
  return bootChrome(stub, Object.assign({
    local: {
      settings: {
        host: '127.0.0.1', port: stub.port, secret: 's3cret',
        autoCapture: true, forceAttachment: true,
      },
    },
  }, extra));
}

test('强制附件：开关打开 + 接管开着 → 下发一条 modifyHeaders 规则', async () => {
  __resetForceAttachmentCache();
  const stub = await startStub({ intercept: true });
  const chrome = bootChromeWithForce(stub);
  try {
    await bootWorker(chrome);
    chrome.runtime.onInstalled.__fire({ reason: 'update' });

    const want = FORCE_ATTACHMENT_EXTENSIONS.length;
    assert.equal(await waitFor(() => chrome.__dnrRules().length === want, 2000), true,
      `规则没有下发（期望 ${want} 条，实际 ${chrome.__dnrRules().length}）`);

    const rule = chrome.__dnrRules().find((r) => r.condition.regexFilter.includes('\\.pdf'));
    assert.ok(rule, '缺少 pdf 规则');
    assert.equal(FORCE_ATTACHMENT_RULE_IDS.includes(rule.id), true);
    assert.equal(rule.action.type, 'modifyHeaders');
    assert.deepEqual(rule.action.responseHeaders, [
      { header: 'content-disposition', operation: 'set', value: 'attachment' },
    ]);
    assert.deepEqual(rule.condition.resourceTypes, ['main_frame']);
    assert.equal(new RegExp(rule.condition.regexFilter, 'i').test('https://a.com/x.pdf'), true);
    assert.equal(new RegExp(rule.condition.regexFilter, 'i').test('https://a.com/x.zip'), false);
  } finally {
    await stub.close();
  }
});

test('manifest：站点权限默认授予（Cookie 默认可用，无授权选项）', () => {
  const mf = JSON.parse(readFileSync(new URL('../manifest.json', import.meta.url), 'utf8'));
  const hosts = mf.host_permissions || [];
  assert.ok(hosts.includes('http://*/*'), '缺少 http 站点权限');
  assert.ok(hosts.includes('https://*/*'), '缺少 https 站点权限');
  assert.equal(mf.optional_host_permissions, undefined, '不应再声明可选站点权限');
  assert.ok((mf.permissions || []).includes('cookies'), '缺少 cookies 权限');
  assert.ok((mf.permissions || []).includes('nativeMessaging'), '缺少 nativeMessaging 权限（自动配对需要）');
});

test('强制附件：客户端关闭自动接管时不下发（避免只强制下载却不接管）', async () => {
  __resetForceAttachmentCache();
  const stub = await startStub({ intercept: false });
  const chrome = bootChromeWithForce(stub);
  try {
    await bootWorker(chrome);
    chrome.runtime.onInstalled.__fire({ reason: 'update' });
    await wait(400);
    assert.equal(chrome.__dnrRules().length, 0, '接管关闭时强制下载只有副作用');
  } finally {
    await stub.close();
  }
});

test('强制附件：关掉开关后清掉已下发的规则', async () => {
  __resetForceAttachmentCache();
  const stub = await startStub({ intercept: true });
  const chrome = bootChromeWithForce(stub);
  try {
    await bootWorker(chrome);
    chrome.runtime.onInstalled.__fire({ reason: 'update' });
    assert.equal(await waitFor(() => chrome.__dnrRules().length > 0), true);

    const saved = await new Promise((resolve) => {
      chrome.runtime.onMessage.__fire({ type: 'save-settings', patch: { forceAttachment: false } }, {}, resolve);
    });
    assert.equal(saved.ok, true);
    assert.equal(await waitFor(() => chrome.__dnrRules().length === 0, 2000), true, '规则没有被清除');
  } finally {
    await stub.close();
  }
});

test('强制附件：DNR 下发失败时返回 applied=false 且 UI 文案为未生效', async () => {
  __resetForceAttachmentCache();
  const stub = await startStub({ intercept: true });
  const chrome = bootChromeWithForce(stub);
  chrome.declarativeNetRequest.updateDynamicRules = async () => { throw new Error('denied'); };
  try {
    await bootWorker(chrome);
    const r = await ask(chrome, { type: 'get-status' });
    assert.equal(r.ok, true);
    assert.equal(r.forceAttachment.apply, true);
    assert.equal(r.forceAttachment.applied, false);
    assert.match(String(r.forceAttachment.error || ''), /denied/);
    assert.equal(describeForceAttachment(r.forceAttachment), '未生效');
  } finally {
    await stub.close();
  }
});

test('下载本页链接：超过 6 条时并发限流发送，全部送达且不超并发上限', async () => {
  const stub = await startStub({ downloadDelayMs: 40 });
  const links = Array.from({ length: 12 }, (_, i) => `https://example.com/f${i}.zip`);
  const chrome = bootChrome(stub, { scriptResult: [{ result: links }] });
  try {
    await bootWorker(chrome);
    chrome.contextMenus.onClicked.__fire(
      { menuItemId: 'kokona-download-page' },
      { id: 8, url: 'https://example.com/page' });
    assert.equal(await waitFor(() => stub.downloads().length === 12, 4000), true, '批量链接没有全部发送');
    assert.ok(stub.peakDownloads() > 1, '批量链接仍是串行发送');
    assert.ok(stub.peakDownloads() <= 6, `并发达到 ${stub.peakDownloads()}，超过上限 6`);
    const got = stub.downloads().map((r) => JSON.parse(r.body).urls[0]).sort();
    assert.deepEqual(got, [...links].sort());
  } finally {
    await stub.close();
  }
});

test('下载本页链接：仅同站链接读取并携带 Cookie，跨站链接不带 Cookie', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub, {
    scriptResult: [{ result: [
      'https://example.com/a.zip',
      'https://sub.example.com/b.zip',
      'https://other.com/c.zip',
    ] }],
  });
  try {
    await bootWorker(chrome);
    chrome.contextMenus.onClicked.__fire(
      { menuItemId: 'kokona-download-page' },
      { id: 7, url: 'https://example.com/page' });
    assert.equal(await waitFor(() => stub.downloads().length === 3, 4000), true, '本页链接没有全部发送');
    const payloads = stub.downloads().map((r) => JSON.parse(r.body));
    const byUrl = new Map(payloads.map((p) => [p.urls[0], p]));
    assert.ok(byUrl.get('https://example.com/a.zip').headers.includes('Cookie: sid=abc123; uid=1'));
    assert.ok(byUrl.get('https://sub.example.com/b.zip').headers.some((h) => h.startsWith('Cookie: ')));
    assert.equal(byUrl.get('https://other.com/c.zip').headers.some((h) => h.startsWith('Cookie: ')), false,
      '跨站链接不应附带 Cookie');
    const queried = chrome.__callsOf('cookies.getAll').map((c) => c.args[0].url).sort();
    assert.deepEqual(queried, ['https://example.com/a.zip', 'https://sub.example.com/b.zip']);
  } finally {
    await stub.close();
  }
});

/* ---------------- 一键开关接管（popup 的 toggle-intercept） ---------------- */

/** 触发 popup 的 toggle-intercept 消息，返回响应。 */
async function sendToggle(chrome, enabled) {
  return new Promise((resolve) => {
    chrome.runtime.onMessage.__fire({ type: 'toggle-intercept', enabled }, {}, resolve);
  });
}

test('一键关闭接管（在线）：写客户端，之后下载不再被接管', async () => {
  const stub = await startStub({ intercept: true });
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);

    const r = await sendToggle(chrome, false);
    assert.equal(r.ok, true);
    assert.equal(r.enabled, false);
    assert.equal(r.source, 'client', '在线时应以客户端为准');
    assert.equal(stub.patchCalls(), 1, '没有把开关写给客户端');
    assert.equal(stub.currentIntercept(), false, '客户端的 interceptBrowserDownloads 没被改成 false');

    // 关掉后新下载不该再被接管
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 91, url: fileUrl(stub, 'off.zip') }));
    await wait(500);
    assert.equal(stub.downloads().length, 0, '接管已关却仍被接管');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0, '接管关时不该取消浏览器下载');
  } finally {
    await stub.close();
  }
});

test('一键开启接管（在线）：写客户端，之后下载被接管', async () => {
  const stub = await startStub({ intercept: false });
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);

    const r = await sendToggle(chrome, true);
    assert.equal(r.ok, true);
    assert.equal(r.enabled, true);
    assert.equal(r.source, 'client');
    assert.equal(stub.currentIntercept(), true, '客户端的 interceptBrowserDownloads 没被改成 true');

    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 92, url: fileUrl(stub, 'on.zip') }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true, '接管已开却没有接管');
  } finally {
    await stub.close();
  }
});

test('离线开关跨浏览器重启保留，客户端写回成功后才移除', async () => {
  const chrome = bootChrome({ port: 1 });
  await bootWorker(chrome);
  const result = await sendToggle(chrome, false);
  assert.equal(result.source, 'local');
  assert.equal(chrome.storage.local.data.settings.autoCapture, false);
  assert.equal(chrome.storage.local.data.pendingIntercept, false);

  // 模拟浏览器重启，仅保留 storage.local。客户端上线后第一次拒绝写入。
  const opts = { intercept: true, rejectPatch: true };
  const stub = await startStub(opts);
  try {
    const local = structuredClone(chrome.storage.local.data);
    local.settings.port = stub.port;
    const restarted = bootChrome(stub, { local });
    await bootWorker(restarted);
    await Promise.all(restarted.runtime.onStartup.__fire());
    assert.equal(stub.currentIntercept(), true);
    assert.equal(restarted.storage.local.data.pendingIntercept, false);
    assert.equal(stub.patchCalls(), 1);

    opts.rejectPatch = false;
    const status = await ask(restarted, { type: 'get-status' });
    assert.equal(status.intercept.enabled, false);
    assert.equal(stub.currentIntercept(), false);
    assert.equal(restarted.storage.local.data.pendingIntercept, undefined);
    await ask(restarted, { type: 'get-status' });
    assert.equal(stub.patchCalls(), 2, '已经同步的选择不应反复覆盖客户端');
  } finally {
    await stub.close();
  }
});

/* ---------------- 自动配对（本机消息宿主） ---------------- */

/** 触发扩展消息，返回响应。 */
async function sendMsg(chrome, msg) {
  return new Promise((resolve) => {
    chrome.runtime.onMessage.__fire(msg, {}, resolve);
  });
}

test('自动配对：未配对时通过本机宿主取回配置并连上客户端', async () => {
  const stub = await startStub({ intercept: true, secret: 'host-secret' });
  const chrome = bootChrome(stub, {
    local: { settings: { host: '127.0.0.1', port: 1, secret: '', autoCapture: true } },
    nativeReply: { ok: true, host: '127.0.0.1', port: stub.port, secret: 'host-secret', version: '1.1.14' },
  });
  try {
    await bootWorker(chrome);

    const resp = await sendMsg(chrome, { type: 'get-status' });
    assert.equal(resp.ok, true);
    assert.equal(resp.status.online, true);
    assert.equal(resp.status.keyValid, true, '自动配对后应验证通过');

    const saved = await chrome.storage.local.get('settings');
    assert.equal(saved.settings.secret, 'host-secret');
    assert.equal(saved.settings.port, stub.port);

    const nativeCalls = chrome.__callsOf('runtime.sendNativeMessage');
    assert.equal(nativeCalls.length, 1, '应只向宿主请求一次');
    assert.equal(nativeCalls[0].args[0], 'com.kokona.downloader');
    assert.deepEqual(nativeCalls[0].args[1], { type: 'get-config', v: 1 });

    const statsReq = stub.requests.filter((r) => r.url === '/api/stats');
    assert.ok(statsReq.length >= 1, '没有用取回的密钥请求 /api/stats 校验');
    assert.equal(statsReq[statsReq.length - 1].headers['x-kokona-secret'], 'host-secret');
  } finally {
    await stub.close();
  }
});

test('自动配对：客户端密钥变更（401）后自动重取配置恢复连接', async () => {
  const stub = await startStub({ intercept: true, secret: 'new-secret' });
  const chrome = bootChrome(stub, {
    local: { settings: { host: '127.0.0.1', port: stub.port, secret: 'old-secret', autoCapture: true } },
    nativeReply: { ok: true, host: '127.0.0.1', port: stub.port, secret: 'new-secret', version: '1.1.14' },
  });
  try {
    await bootWorker(chrome);

    const resp = await sendMsg(chrome, { type: 'get-status' });
    assert.equal(resp.status.online, true);
    assert.equal(resp.status.keyValid, true, '401 后应靠自动配对自愈');

    const saved = await chrome.storage.local.get('settings');
    assert.equal(saved.settings.secret, 'new-secret', '应保存宿主返回的新密钥');
    assert.ok(chrome.__callsOf('runtime.sendNativeMessage').length >= 1);
  } finally {
    await stub.close();
  }
});

test('自动配对：宿主未注册时静默降级，不写入假配置', async () => {
  const stub = await startStub({ intercept: true, mode: 'unauthorized' });
  const chrome = bootChrome(stub, {
    local: { settings: { host: '127.0.0.1', port: stub.port, secret: '', autoCapture: true } },
    nativeError: 'Specified native messaging host not found.',
  });
  try {
    await bootWorker(chrome);

    const resp = await sendMsg(chrome, { type: 'get-status' });
    assert.equal(resp.ok, true);
    assert.equal(resp.status.online, true);
    assert.equal(resp.status.keyValid, false);

    const saved = await chrome.storage.local.get('settings');
    assert.equal(saved.settings.secret, '', '宿主缺失时不应写入配置');
    assert.ok(chrome.__callsOf('runtime.sendNativeMessage').length >= 1, '应尝试过本机宿主');
  } finally {
    await stub.close();
  }
});

test('自动配对：客户端离线时先把宿主配置落盘，等上线后连上', async () => {
  // 端口 1 大概率没人监听，模拟客户端未运行
  const chrome = bootChrome({ port: 1 }, {
    local: { settings: { host: '127.0.0.1', port: 1, secret: '', autoCapture: true } },
    nativeReply: { ok: true, host: '127.0.0.1', port: 1, secret: 'offline-secret', version: '1.1.14' },
  });
  await bootWorker(chrome);

  const resp = await sendMsg(chrome, { type: 'get-status' });
  assert.equal(resp.status.online, false);
  const saved = await chrome.storage.local.get('settings');
  assert.equal(saved.settings.secret, 'offline-secret', '客户端离线时也应先保存宿主给的配置');
});

/* ---------------- 并发闸门满（503）：忙 ≠ 客户端未运行 ---------------- */

test('ping 返回 503（并发闸门满）时徽章显示忙，且不触发自动配对', async () => {
  const stub = await startStub({ pingStatus: 503 });
  const chrome = bootChrome(stub, {
    // 宿主可用：一旦误触发配对，就能从调用次数上发现
    nativeReply: { ok: true, host: '127.0.0.1', port: stub.port, secret: 's3cret', version: '1.1.14' },
  });
  try {
    await bootWorker(chrome);

    const resp = await sendMsg(chrome, { type: 'get-status' });
    assert.equal(resp.ok, true);
    assert.equal(resp.status.online, true, '客户端在跑只是忙，不该报成离线');

    const texts = chrome.__callsOf('action.setBadgeText');
    assert.equal(texts.at(-1).args[0].text, '!', '忙时徽章应显示警示（而不是 OFF）');
    const colors = chrome.__callsOf('action.setBadgeBackgroundColor');
    assert.equal(colors.at(-1).args[0].color, '#C77B2A', '忙应使用 warning 橙色');
    const titles = chrome.__callsOf('action.setTitle');
    assert.match(titles.at(-1).args[0].title, /忙/, '徽章标题应说明"客户端正忙"');
    assert.equal(titles.at(-1).args[0].title.includes('未运行'), false, '忙不是没装/没开，不该提示客户端未运行');

    assert.equal(chrome.__callsOf('runtime.sendNativeMessage').length, 0, '忙时不该白跑一次自动配对');
    assert.equal(chrome.__callsOf('notifications.create').length, 0, '忙时不该弹「客户端未运行」通知');
  } finally {
    await stub.close();
  }
});

test('ping 连接失败（fetch reject）时仍报未运行并触发一次自动配对', async () => {
  // 端口 1 没人监听：这是真正的连接层失败，不是"忙"
  const chrome = bootChrome({ port: 1 }, {
    local: { settings: { host: '127.0.0.1', port: 1, secret: 's3cret', autoCapture: true } },
    nativeReply: { ok: true, host: '127.0.0.1', port: 1, secret: 'off-secret', version: '1.1.14' },
  });
  await bootWorker(chrome);

  const resp = await sendMsg(chrome, { type: 'get-status' });
  assert.equal(resp.status.online, false, '连接层失败仍应判为离线');

  const texts = chrome.__callsOf('action.setBadgeText');
  assert.equal(texts.at(-1).args[0].text, 'OFF', '离线仍显示 OFF');
  const titles = chrome.__callsOf('action.setTitle');
  assert.match(titles.at(-1).args[0].title, /未运行/);

  assert.equal(chrome.__callsOf('runtime.sendNativeMessage').length, 1, '离线仍应尝试一次自动配对（原有行为）');
});

/* ---------------- 批次 A 回归：EXT-M1/M2/M4/M5 ---------------- */

test('EXT-M4：在线关闭接管同步本地兜底，客户端离线后不再暂停/转发', async () => {
  const stub = await startStub({ intercept: true });
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    const r = await sendToggle(chrome, false);
    assert.equal(r.source, 'client');
    const local = await chrome.storage.local.get('settings');
    assert.equal(local.settings.autoCapture, false, '在线关闭后本地 autoCapture 未同步，离线会退回旧值');

    // 模拟缓存过期 + 客户端离线：此时应回退本地 autoCapture=false
    delete chrome.storage.session.data.interceptCache;
    await stub.close();
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 501, url: fileUrl(stub, 'fallback.zip') }));
    await wait(600);
    assert.equal(stub.downloads().length, 0, '在线已关闭，离线回退却仍尝试转发');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0);
    assert.equal(chrome.__callsOf('downloads.resume').length, 1, '暂停后应恢复浏览器下载');
  } finally {
    await stub.close();
  }
});

test('EXT-M5：一键关闭接管同步清除 DNR 强制附件规则', async () => {
  __resetForceAttachmentCache();
  const stub = await startStub({ intercept: true });
  const chrome = bootChromeWithForce(stub);
  try {
    await bootWorker(chrome);
    chrome.runtime.onInstalled.__fire({ reason: 'update' });
    assert.equal(await waitFor(() => chrome.__dnrRules().length > 0), true, '强制附件规则未下发');

    const r = await sendToggle(chrome, false);
    assert.equal(r.ok, true);
    assert.equal(await waitFor(() => chrome.__dnrRules().length === 0, 1500), true,
      '关闭接管后 DNR 强制附件规则仍残留');
  } finally {
    await stub.close();
  }
});

test('EXT-M5：站点放行名单进入 DNR excludedRequestDomains，恢复后移除', async () => {
  __resetForceAttachmentCache();
  const stub = await startStub({ intercept: true });
  const chrome = bootChromeWithForce(stub);
  try {
    await bootWorker(chrome);
    chrome.runtime.onInstalled.__fire({ reason: 'update' });
    assert.equal(await waitFor(() => chrome.__dnrRules().length > 0), true);

    await ask(chrome, { type: 'set-site-bypass', url: 'https://www.example.com/x', bypassed: true });
    assert.equal(await waitFor(() => chrome.__dnrRules().every((r) => r.condition.excludedRequestDomains?.includes('example.com')), 1500),
      true, '站点放行未排除 DNR 强制附件规则');

    await ask(chrome, { type: 'set-site-bypass', url: 'https://www.example.com/x', bypassed: false });
    assert.equal(await waitFor(() => chrome.__dnrRules().every((r) => !r.condition.excludedRequestDomains), 1500),
      true, '取消站点放行后排除域未更新');
  } finally {
    await stub.close();
  }
});

test('EXT-M1：暂停失败时不转发、不取消、不擦除浏览器下载', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub, { pauseError: 'cannot pause' });
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 511, url: fileUrl(stub, 'small.zip') }));
    await wait(500);
    assert.equal(stub.downloads().length, 0, '暂停失败仍转发了任务，会与浏览器重复下载');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0);
    assert.equal(chrome.__callsOf('downloads.erase').length, 0);
  } finally {
    await stub.close();
  }
});

test('EXT-M1：暂停后条目已完成时跳过转发并保留历史', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub, {
    search: (q) => [{ id: q && q.id, state: 'complete' }],
  });
  try {
    await bootWorker(chrome);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 512, url: fileUrl(stub, 'tiny.zip') }));
    await wait(500);
    assert.equal(stub.downloads().length, 0, '已完成的小文件不应再转发');
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0);
    assert.equal(chrome.__callsOf('downloads.erase').length, 0, '不能擦除已完成的浏览器历史');
  } finally {
    await stub.close();
  }
});

test('EXT-M2：SW 重启时恢复上次被扩展暂停的浏览器下载', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub, {
    session: { pausedByCapture: [55] },
    search: (q) => [{ id: q && q.id, state: 'in_progress', paused: true }],
  });
  try {
    await bootWorker(chrome);
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.resume').some((c) => c.args[0] === 55), 1500),
      true, 'SW 重启后没有恢复被暂停的下载');
    assert.equal(chrome.storage.session.data.pausedByCapture, undefined, '恢复后应清理暂停记录');
  } finally {
    await stub.close();
  }
});

test('右键手动发送离线时不声称已经改用浏览器', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  await stub.close();
  await bootWorker(chrome);
  chrome.contextMenus.onClicked.__fire({ menuItemId: 'kokona-download', linkUrl: fileUrl(stub, 'manual.bin') }, {});
  assert.equal(await waitFor(() => chrome.__callsOf('notifications.create').length > 0), true);
  const note = chrome.__callsOf('notifications.create')[0].args[0];
  assert.match(note.title, /未运行/);
  assert.doesNotMatch(note.message, /浏览器/);
  assert.equal(chrome.__callsOf('downloads.download').length, 0);
  assert.equal(chrome.__callsOf('downloads.resume').length, 0);
});

test('右键浏览器下载发起失败不会放行下一次同链接下载', async () => {
  const stub = await startStub();
  const chrome = bootChrome(stub);
  try {
    chrome.downloads.download = async () => { throw new Error('download failed'); };
    await bootWorker(chrome);
    const url = fileUrl(stub, 'retry.bin');
    chrome.contextMenus.onClicked.__fire({ menuItemId: 'kokona-browser', linkUrl: url }, {});
    assert.equal(await waitFor(() => chrome.__callsOf('notifications.create').length === 1), true);
    chrome.downloads.onCreated.__fire(makeDownloadItem({ id: 84, url }));
    assert.equal(await waitFor(() => stub.downloads().length === 1), true);
  } finally {
    await stub.close();
  }
});

test('子域显示所继承的父域规则，恢复时仅删除已经展示的规则', async () => {
  __resetForceAttachmentCache();
  const stub = await startStub();
  const chrome = bootChromeWithForce(stub);
  try {
    await bootWorker(chrome);
    const root = 'https://www.example.com/';
    const url = 'https://cdn.example.com/download';
    const update = (url, bypassed, ruleSite) =>
      ask(chrome, { type: 'set-site-bypass', url, bypassed, ruleSite });
    await update(url, true);
    await update(root, true);
    const localRule = await ask(chrome, { type: 'get-site-state', url });
    assert.equal(localRule.ruleSite, 'cdn.example.com');
    const inherited = await update(url, false, localRule.ruleSite);
    assert.equal(inherited.site, 'cdn.example.com');
    assert.equal(inherited.ruleSite, 'example.com');
    assert.equal(inherited.bypassed, true);
    const stale = await update(url, false, localRule.ruleSite);
    assert.equal(stale.code, 'rule-changed');
    assert.equal(stale.ruleSite, 'example.com');
    const rules = chrome.__dnrRules();
    assert.equal(rules.length, FORCE_ATTACHMENT_EXTENSIONS.length);
    assert.ok(rules.every((r) => r.condition.excludedRequestDomains?.includes('example.com')));
    const current = await ask(chrome, { type: 'get-site-state', url });
    assert.equal(current.ruleSite, 'example.com');
    const restored = await update(url, false, current.ruleSite);
    assert.equal(restored.bypassed, false);
    assert.equal((await ask(chrome, { type: 'get-site-state', url: root })).bypassed, false);
    assert.ok(chrome.__dnrRules().every((r) => !r.condition.excludedRequestDomains));
  } finally {
    await stub.close();
  }
});

test('客户端接单后查询或取消失败，唤醒时只重试取消，不重新转发或恢复', async () => {
  const stub = await startStub();
  try {
    const first = bootChrome(stub);
    const search = first.downloads.search;
    let checks = 0;
    first.downloads.search = async (q) => {
      if (q.id === 31 && ++checks === 2) throw new Error('search failed');
      return search(q);
    };
    first.downloads.cancel = async () => { throw new Error('cancel failed'); };
    await bootWorker(first);
    const items = [31, 32].map((id) => makeDownloadItem({ id, url: fileUrl(stub, id + '.zip') }));
    for (const item of items) first.downloads.onCreated.__fire(item);
    assert.equal(await waitFor(() => first.__callsOf('notifications.create').length === 2), true);
    assert.equal(stub.downloads().length, 2);
    assert.equal(first.__callsOf('downloads.erase').length, 0);
    assert.equal(first.__callsOf('downloads.resume').length, 0);
    assert.deepEqual(await pendingDownloads(), { 31: 'cancel', 32: 'cancel' });

    const next = bootChrome(stub, { session: first.storage.session.data });
    next.downloads.search = async ({ id }) => [{ id, state: 'in_progress', paused: true }];
    await bootWorker(next);
    for (const item of items) next.downloads.onCreated.__fire(item);
    assert.equal(await waitFor(() => next.__callsOf('downloads.erase').length === 2), true);
    await wait(100);
    assert.deepEqual(await pendingDownloads(), {});
    assert.deepEqual(next.__callsOf('downloads.cancel').map((c) => c.args[0]), [31, 32]);
    assert.deepEqual(next.__callsOf('downloads.erase').map((c) => c.args[0]), [
      { id: 31, state: 'interrupted' }, { id: 32, state: 'interrupted' },
    ]);
    assert.equal(next.__callsOf('downloads.pause').length, 0);
    assert.equal(next.__callsOf('downloads.resume').length, 0);
    assert.equal(stub.downloads().length, 2);
  } finally {
    await stub.close();
  }
});

test('并发登记和收尾保留其他下载，唤醒不再取消已完成或用户已恢复的下载', async () => {
  const first = makeChrome();
  await bootWorker(first);
  const ids = [101, 102, 103, 104];
  const claims = await Promise.all([...ids, 104].map((id) => setDownloadAction(id, 'resume')));
  assert.deepEqual(claims, [true, true, true, true, false]);
  assert.deepEqual(Object.keys(await pendingDownloads()), ids.map(String));
  await Promise.all([
    setDownloadAction(101, 'cancel'), setDownloadAction(102, null), setDownloadAction(103, 'cancel'),
  ]);
  assert.deepEqual(await pendingDownloads(), { 101: 'cancel', 103: 'cancel', 104: 'resume' });

  const next = makeChrome({ session: first.storage.session.data });
  next.downloads.search = async ({ id }) => [{
    id, state: id === 101 ? 'complete' : 'in_progress', paused: id === 104,
  }];
  await bootWorker(next);
  assert.equal(await waitFor(() => next.__callsOf('downloads.resume').length === 1), true);
  assert.deepEqual(next.__callsOf('downloads.resume')[0].args, [104]);
  assert.equal(next.__callsOf('downloads.cancel').length, 0);
  assert.equal(next.__callsOf('downloads.erase').length, 0);
  assert.deepEqual(await pendingDownloads(), {});
});

test('同一链接并发转发失败时保留所有原生下载', async () => {
  const stub = await startStub({ mode: 'server-error' });
  try {
    const chrome = bootChrome(stub);
    await bootWorker(chrome);
    for (const id of [51, 52]) {
      chrome.downloads.onCreated.__fire(makeDownloadItem({ id, url: fileUrl(stub, 'same.zip') }));
    }
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.resume').length === 2), true);
    assert.equal(stub.downloads().length, 1);
    assert.equal(chrome.__callsOf('downloads.cancel').length, 0);
    assert.equal(chrome.__callsOf('downloads.erase').length, 0);
  } finally {
    await stub.close();
  }
});

test('并发下载不同地址各自等待客户端接单', async () => {
  const stub = await startStub({ downloadDelayMs: 60 });
  const chrome = bootChrome(stub);
  try {
    await bootWorker(chrome);
    for (const [id, name] of [[61, 'Aa.zip'], [62, 'B@.zip']]) {
      chrome.downloads.onCreated.__fire(makeDownloadItem({ id, url: fileUrl(stub, name) }));
    }
    assert.equal(await waitFor(() => chrome.__callsOf('downloads.cancel').length === 2), true);
    assert.equal(stub.downloads().length, 2);
  } finally {
    await stub.close();
  }
});
