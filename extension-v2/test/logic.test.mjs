import test from 'node:test';
import assert from 'node:assert/strict';

import {
  isSupportedUrl, urlKey, baseName, normalizeSettings, baseUrl, isOwnApiUrl,
  buildHeaders, buildPayload, mapDownloadResponse, isFreshDownload, shouldCapture,
  classifyRangeProbe, probeNotice,
  siteKeyOf, hostBelongsToSite, isSiteKeyBypassed, isDownloadSiteBypassed,
  parseNativeConfig,
} from '../lib/logic.js';
import { TIMEOUT_DOWNLOAD, TIMEOUT_KEY, TIMEOUT_PING } from '../lib/api.js';

test('isSupportedUrl 只接受 http/https/ftp', () => {
  assert.equal(isSupportedUrl('http://a/b.zip'), true);
  assert.equal(isSupportedUrl('https://a/b.zip'), true);
  assert.equal(isSupportedUrl('ftp://a/b.zip'), true);
  assert.equal(isSupportedUrl('file:///c:/a.zip'), false);
  assert.equal(isSupportedUrl('blob:https://a/uuid'), false);
  assert.equal(isSupportedUrl('magnet:?xt=urn:btih:x'), false);
  assert.equal(isSupportedUrl(''), false);
  assert.equal(isSupportedUrl('不是地址'), false);
});

test('urlKey 忽略锚点且稳定', () => {
  assert.equal(urlKey('https://a/b.zip#x'), urlKey('https://a/b.zip#y'));
  assert.notEqual(urlKey('https://a/b.zip'), urlKey('https://a/c.zip'));
  assert.match(urlKey('https://a/b.zip'), /^[0-9a-f]+$/);
});

test('baseName 去掉查询串并解码', () => {
  assert.equal(baseName('/d/%E6%8A%A5%E5%91%8A.pdf?x=1'), '报告.pdf');
  assert.equal(baseName('/d/a.zip#frag'), 'a.zip');
  assert.equal(baseName(''), '');
});

test('normalizeSettings 容忍被粘成 URL 的地址', () => {
  const s = normalizeSettings({ host: 'http://192.168.1.5:16800/api', port: 'x', secret: ' abc ' });
  assert.equal(s.host, '192.168.1.5');
  assert.equal(s.port, 16800);
  assert.equal(s.secret, 'abc');
});

test('normalizeSettings 默认值', () => {
  const s = normalizeSettings(undefined);
  assert.equal(s.host, '127.0.0.1');
  assert.equal(s.port, 16800);
  assert.equal(s.autoCapture, true);
  assert.equal(s.forceAttachment, false);
});

test('baseUrl 与自身接口识别', () => {
  const s = normalizeSettings({ host: '127.0.0.1', port: 16800 });
  assert.equal(baseUrl(s), 'http://127.0.0.1:16800');
  assert.equal(isOwnApiUrl('http://127.0.0.1:16800/api/download', s), true);
  assert.equal(isOwnApiUrl('http://127.0.0.1:16800/file.zip', s), false);
  assert.equal(isOwnApiUrl('http://example.com/api/download', s), false);
});

test('buildHeaders 只保留非空项', () => {
  assert.deepEqual(buildHeaders({}), []);
  assert.deepEqual(buildHeaders({ cookie: ' a=1 ', userAgent: '', acceptLanguage: 'zh-CN' }),
    ['Cookie: a=1', 'Accept-Language: zh-CN']);
});

test('buildPayload 不猜文件名，带 referer 与 headers', () => {
  const p = buildPayload({
    url: 'https://a/b.zip',
    referrer: 'https://a/page',
    session: { cookie: 'sid=1', userAgent: 'UA/1' },
  });
  assert.deepEqual(p.urls, ['https://a/b.zip']);
  assert.equal(p.referer, 'https://a/page');
  assert.equal('filename' in p, false);
  assert.deepEqual(p.headers, ['Cookie: sid=1', 'User-Agent: UA/1']);
});

test('buildPayload 用户显式给文件名才带', () => {
  const p = buildPayload({ url: 'https://a/b', filename: '季度报告.pdf' });
  assert.equal(p.filename, '季度报告.pdf');
  assert.equal('headers' in p, false);
});

test('mapDownloadResponse 覆盖各状态码', () => {
  assert.deepEqual(mapDownloadResponse(200, { ok: true, gid: 'g1' }), { ok: true, gid: 'g1', duplicate: false, confirm: false });
  assert.equal(mapDownloadResponse(401, null).code, 'unauthorized');
  assert.equal(mapDownloadResponse(409, null).duplicate, true);
  assert.equal(mapDownloadResponse(409, null).ok, true);
  assert.equal(mapDownloadResponse(423, null).code, 'busy');
  assert.equal(mapDownloadResponse(503, { error: 'busy' }).code, 'busy');
  assert.equal(mapDownloadResponse(500, null).code, 'server');
  assert.equal(mapDownloadResponse(418, null).code, 'http');
});

test('mapDownloadResponse：200 但 body 不可识别时不算成功', () => {
  // body 为空（非 JSON / 中间层错误页）时若判成功，后台会立刻取消浏览器下载 → "两头都没有"
  const r = mapDownloadResponse(200, null);
  assert.equal(r.ok, false);
  assert.equal(r.code, 'bad-body');
  assert.equal(mapDownloadResponse(200, {}).ok, false);
  assert.equal(mapDownloadResponse(201, {}).code, 'bad-body');
});

test('parseNativeConfig 只接受合法的回环配对配置', () => {
  assert.deepEqual(
    parseNativeConfig({ ok: true, host: '127.0.0.1', port: 16800, secret: ' a1b2 ' }),
    { host: '127.0.0.1', port: 16800, secret: 'a1b2' },
  );
  assert.deepEqual(
    parseNativeConfig({ ok: true, host: 'localhost', port: 1, secret: 's' }),
    { host: 'localhost', port: 1, secret: 's' },
  );
  assert.equal(parseNativeConfig(null), null);
  assert.equal(parseNativeConfig({ ok: false, code: 'no-settings' }), null);
  assert.equal(parseNativeConfig({ ok: true, host: 'evil.com', port: 16800, secret: 'x' }), null);
  assert.equal(parseNativeConfig({ ok: true, host: '127.0.0.1', port: 0, secret: 'x' }), null);
  assert.equal(parseNativeConfig({ ok: true, host: '127.0.0.1', port: 70000, secret: 'x' }), null);
  assert.equal(parseNativeConfig({ ok: true, host: '127.0.0.1', port: 16800, secret: '' }), null);
  assert.equal(parseNativeConfig({ ok: true, host: '127.0.0.1', port: 'abc', secret: 'x' }), null);
});

test('isFreshDownload 挡住历史回放', () => {
  const sessionStart = Date.parse('2026-11-02T10:00:00Z');
  const fresh = { state: 'in_progress', filename: '', startTime: '2026-11-02T10:05:00Z' };
  assert.equal(isFreshDownload(fresh, sessionStart), true);

  assert.equal(isFreshDownload({ ...fresh, state: 'complete' }, sessionStart), false);
  // filename 已填不代表回放：浏览器可能在 onCreated 前就把建议名解析好了
  assert.equal(isFreshDownload({ ...fresh, filename: 'C:\\x.zip' }, sessionStart), true);
  assert.equal(isFreshDownload({ ...fresh, startTime: '2026-11-02T09:00:00Z' }, sessionStart), false);
});

test('shouldCapture 组合判定', () => {
  const settings = normalizeSettings({});
  const item = { state: 'in_progress', filename: '', url: 'https://a/b.zip', startTime: new Date().toISOString() };
  assert.equal(shouldCapture(item, settings, Date.now() - 60000), true);
  assert.equal(shouldCapture(item, { ...settings, autoCapture: false }, Date.now() - 60000), false);
  assert.equal(shouldCapture({ ...item, url: 'blob:x' }, settings, Date.now() - 60000), false);
  assert.equal(shouldCapture({ ...item, url: 'http://127.0.0.1:16800/api/download' }, settings, Date.now() - 60000), false);
});

test('classifyRangeProbe：206 支持，200/416 不支持，其余未知', () => {
  assert.equal(classifyRangeProbe(206), 'yes');
  assert.equal(classifyRangeProbe(200), 'no');
  assert.equal(classifyRangeProbe(416), 'no');
  assert.equal(classifyRangeProbe(403), 'unknown');
  assert.equal(classifyRangeProbe(404), 'unknown');
  assert.equal(classifyRangeProbe(503), 'unknown');
  assert.equal(classifyRangeProbe(0), 'unknown');
});

test('probeNotice 只对明确不支持给出提示', () => {
  assert.match(probeNotice('no'), /不支持多线程/);
  assert.equal(probeNotice('yes'), '');
  assert.equal(probeNotice('unknown'), '');
});

test('siteKeyOf 归一化站点键：小写、去 www.、忽略端口与路径', () => {
  assert.equal(siteKeyOf('https://www.Apple.com/store?x=1'), 'apple.com');
  assert.equal(siteKeyOf('https://apple.com/'), 'apple.com');
  assert.equal(siteKeyOf('http://127.0.0.1:16830/page'), '127.0.0.1');
  assert.equal(siteKeyOf('ftp://files.example.com/a.bin'), 'files.example.com');
  assert.equal(siteKeyOf(''), '');
  assert.equal(siteKeyOf('not a url'), '');
  assert.equal(siteKeyOf('blob:https://a/uuid'), '');
});

test('siteKeyOf 不把 www.com 剥成公共后缀，并去掉尾点（EXT-M9）', () => {
  assert.equal(siteKeyOf('https://www.com/x'), 'www.com');
  assert.equal(hostBelongsToSite('evil.com', siteKeyOf('https://www.com/x')), false);
  assert.equal(siteKeyOf('https://www.co.uk/x'), 'www.co.uk');
  assert.equal(hostBelongsToSite('shop.co.uk', siteKeyOf('https://www.co.uk/x')), false);
  assert.equal(siteKeyOf('https://example.com./x'), 'example.com');
  assert.equal(hostBelongsToSite('example.com.', 'example.com'), true);
  assert.equal(siteKeyOf('https://www.example.com./x'), 'example.com');
});

test('hostBelongsToSite：子域算同一站，相似后缀不算', () => {
  assert.equal(hostBelongsToSite('apple.com', 'apple.com'), true);
  assert.equal(hostBelongsToSite('support.apple.com', 'apple.com'), true);
  assert.equal(hostBelongsToSite('notapple.com', 'apple.com'), false);
  assert.equal(hostBelongsToSite('apple.com.evil.com', 'apple.com'), false);
  assert.equal(hostBelongsToSite('', 'apple.com'), false);
});

// 决策锁：客户端在返回 gid 之前会同步做一次文件名预解析，其每跳 HTTP 超时是 6s
// （RemoteNameResolver.Http.Timeout）。扩展若在此之后才 abort，就会判 offline 并恢复浏览器下载，
// 而客户端线程仍可能在探测成功后建任务 → 浏览器与客户端同时下同一文件（双份流量/落盘）。
// 因此 TIMEOUT_DOWNLOAD 必须明显大于 6s；历史上是 5000，正是缺陷根因。
test('TIMEOUT_DOWNLOAD 不低于 15000ms（必须明显大于客户端预解析单跳 6s）', () => {
  assert.ok(TIMEOUT_DOWNLOAD >= 15000, `TIMEOUT_DOWNLOAD=${TIMEOUT_DOWNLOAD}，应 >= 15000`);
});

test('TIMEOUT_DOWNLOAD 仍是三个超时中最长的', () => {
  assert.ok(TIMEOUT_DOWNLOAD > TIMEOUT_KEY, `TIMEOUT_DOWNLOAD=${TIMEOUT_DOWNLOAD} 应 > TIMEOUT_KEY=${TIMEOUT_KEY}`);
  assert.ok(TIMEOUT_DOWNLOAD > TIMEOUT_PING, `TIMEOUT_DOWNLOAD=${TIMEOUT_DOWNLOAD} 应 > TIMEOUT_PING=${TIMEOUT_PING}`);
});

test('站点放行名单命中：referrer 或文件地址任一命中', () => {
  const sites = { 'apple.com': Date.now() };
  assert.equal(isSiteKeyBypassed('apple.com', sites), true);
  assert.equal(isSiteKeyBypassed('support.apple.com', sites), true);
  assert.equal(isSiteKeyBypassed('microsoft.com', sites), false);
  assert.equal(isSiteKeyBypassed('', sites), false);

  // 页面在 apple.com，文件在 CDN：按 referrer 命中
  assert.equal(isDownloadSiteBypassed(
    { referrer: 'https://www.apple.com/downloads/', url: 'https://cdn.other.com/x.dmg' }, sites), true);
  // 用户直接打开直链：按文件地址命中
  assert.equal(isDownloadSiteBypassed(
    { referrer: '', url: 'https://download.apple.com/x.dmg' }, sites), true);
  assert.equal(isDownloadSiteBypassed(
    { referrer: 'https://microsoft.com/', url: 'https://cdn.other.com/x.dmg' }, sites), false);
  assert.equal(isDownloadSiteBypassed({ referrer: '', url: '' }, sites), false);
  assert.equal(isDownloadSiteBypassed({ referrer: 'https://apple.com/', url: '' }, {}), false);
});
