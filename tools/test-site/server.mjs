#!/usr/bin/env node
/**
 * 海兔下载器 · 本地下载链接测试站
 *
 * 启动：node tools/test-site/server.mjs
 * 首页：http://127.0.0.1:18080/
 *
 * 特性：
 *  - 覆盖直链 / 文件名解析 / 重定向 / Range 与不支持 Range / 未知长度 / 错误码 /
 *    Cookie、Referer、Basic 鉴权 / 断线重试 / 暂停续传 / 远端内容变化 / 批量页面链接 等场景
 *  - 主站 127.0.0.1:18080；跨源站 127.0.0.2:18081（不同主机名，用于验证敏感头/ Cookie 剥离）
 *  - 内置请求日志、跨源收到请求头查看、下载文件 SHA-256 自检
 *  - 只监听本机回环地址，不访问外网
 */
import http from 'node:http';
import crypto from 'node:crypto';

const argNum = (name, fallback) => {
  const hit = process.argv.find((a) => a.startsWith(name + '='));
  return hit ? Number(hit.slice(name.length + 1)) : fallback;
};

const MAIN_HOST = '127.0.0.1';
const MAIN_PORT = argNum('--port', Number(process.env.KOKONA_TEST_SITE_PORT || 18080));
const CROSS_HOST = '127.0.0.2';
const CROSS_PORT = argNum('--cross-port', Number(process.env.KOKONA_TEST_SITE_CROSS_PORT || 18081));
const COOKIE_NAME = 'test_cookie';
const COOKIE_VALUE = 'secret123';
const CROSS_BASE = `http://${CROSS_HOST}:${CROSS_PORT}`;

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const nowText = () => new Date().toLocaleTimeString('zh-CN', { hour12: false });

/* ======================= 载荷生成（确定性内容 + SHA-256） ======================= */

const payloadCache = new Map();
function makePayload(size, seed) {
  const key = `${size}:${seed}`;
  if (payloadCache.has(key)) return payloadCache.get(key);
  const buf = Buffer.allocUnsafe(size);
  if (size > 0) {
    const blockSize = Math.min(size, 64 * 1024);
    const block = Buffer.alloc(blockSize);
    let x = (seed >>> 0) || 0x9e3779b9;
    for (let i = 0; i + 4 <= blockSize; i += 4) {
      x ^= x << 13; x ^= x >>> 17; x ^= x << 5; x >>>= 0;
      block.writeUInt32LE(x >>> 0, i);
    }
    for (let off = 0; off < size; off += blockSize) {
      block.copy(buf, off, 0, Math.min(blockSize, size - off));
    }
  }
  const sha256 = crypto.createHash('sha256').update(buf).digest('hex');
  const meta = { buf, size, sha256, label: `payload-${size}-${seed.toString(16)}` };
  payloadCache.set(key, meta);
  return meta;
}

const MB = 1024 * 1024;
const KB = 1024;

// 各场景使用的载荷（相同 seed/大小共用，便于下载后哈希自检）
const P = {
  report: makePayload(2 * MB, 0x101),
  archive: makePayload(1536 * KB, 0x102),
  installer: makePayload(2 * MB, 0x103),
  encodedName: makePayload(1 * MB, 0x104),
  apostrophe: makePayload(512 * KB, 0x105),
  comma: makePayload(512 * KB, 0x106),
  quoted: makePayload(512 * KB, 0x107),
  urlDecode: makePayload(1 * MB, 0x108),
  duplicate: makePayload(512 * KB, 0x109),
  traversal: makePayload(64 * KB, 0x10a),
  cross: makePayload(1536 * KB, 0x10b),
  range: makePayload(8 * MB, 0x10c),
  ignored: makePayload(2 * MB, 0x10d),
  chunked: makePayload(768 * KB, 0x10e),
  slow: makePayload(4 * MB, 0x10f),
  big: makePayload(64 * MB, 0x110),
  stable: makePayload(4 * MB, 0x111),
  cookie: makePayload(1 * MB, 0x112),
  referer: makePayload(1 * MB, 0x113),
  flaky: makePayload(2 * MB, 0x114),
  slowHeaders: makePayload(512 * KB, 0x115),
  empty: makePayload(0, 0),
  batch: makePayload(256 * KB, 0x117),
  batchCross: makePayload(256 * KB, 0x118),
  volatileV1: makePayload(3 * MB, 0x119),
  volatileV2: makePayload(3 * MB, 0x11a),
};

const HTML_PAGE = `<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8"><title>伪装成 HTML 的下载</title></head>
<body style="background:#12121a;color:#e8e8f0;font-family:sans-serif;padding:40px">
<h1>这是一个 HTML 页面</h1>
<p>但它带着 <code>Content-Disposition: attachment</code>，应作为文件下载而不是被浏览器渲染。</p>
</body></html>`;
const HTML_META = {
  buf: Buffer.from(HTML_PAGE, 'utf8'),
  size: Buffer.byteLength(HTML_PAGE, 'utf8'),
  sha256: crypto.createHash('sha256').update(HTML_PAGE, 'utf8').digest('hex'),
  label: 'html-attachment',
};

/* ======================= 请求日志与状态 ======================= */

const requestLog = [];
let logSeq = 0;
function recordReq(req, status, bytes, note = '', origin = 'main') {
  const pathOnly = (req.url || '').split('?')[0];
  if (pathOnly === '/' || pathOnly === '/favicon.ico' || pathOnly.startsWith('/api/')) return;
  const h = req.headers || {};
  requestLog.push({
    id: ++logSeq,
    t: nowText(),
    origin,
    method: req.method,
    path: req.url,
    range: h.range || '',
    cookie: h.cookie ? '有' : '',
    referer: h.referer ? '有' : '',
    authorization: h.authorization ? '有' : '',
    status,
    bytes,
    note,
  });
  if (requestLog.length > 150) requestLog.shift();
}

const state = {
  flakyDropped: false,
  volatileVersion: 1,
  lastMainRedirectHeaders: null,
};

/* ======================= 通用响应工具 ======================= */

function sendText(res, req, status, text, extraHeaders = {}, note = '', origin = 'main') {
  const buf = Buffer.from(text, 'utf8');
  res.writeHead(status, {
    'Content-Type': 'text/plain; charset=utf-8',
    'Content-Length': buf.length,
    'Cache-Control': 'no-store',
    ...extraHeaders,
  });
  recordReq(req, status, req.method === 'HEAD' ? 0 : buf.length, note, origin);
  res.end(req.method === 'HEAD' ? undefined : buf);
}

function redirect(res, req, location, note = '') {
  res.writeHead(302, { Location: location, 'Content-Length': 0, 'Cache-Control': 'no-store' });
  recordReq(req, 302, 0, note || `-> ${location}`);
  res.end();
}

async function streamBuf(res, buf, start, len, rateKbps) {
  if (res.writableEnded || res.destroyed || len <= 0) return;
  const rate = rateKbps > 0 ? rateKbps * 1024 : 0;
  const chunkSize = rate > 0 ? (rateKbps <= 200 ? 8 * 1024 : 16 * 1024) : 64 * 1024;
  const t0 = Date.now();
  let sent = 0;
  while (sent < len) {
    if (res.destroyed || res.writableEnded) return;
    const n = Math.min(chunkSize, len - sent);
    const ok = res.write(buf.subarray(start + sent, start + sent + n));
    sent += n;
    if (!ok) {
      await new Promise((resolve) => {
        const done = () => { res.off('drain', done); res.off('close', done); res.off('error', done); resolve(); };
        res.once('drain', done); res.once('close', done); res.once('error', done);
      });
    }
    if (res.destroyed) return;
    if (rate > 0) {
      const wait = (sent / rate) * 1000 - (Date.now() - t0);
      if (wait > 0) await sleep(wait);
    }
  }
  if (!res.destroyed && !res.writableEnded) res.end();
}

/**
 * 发送文件载荷。支持 Range / 无视 Range（撒谎）/ 限速 / 自定义 Content-Disposition / ETag。
 */
async function servePayload(req, res, meta, opts = {}) {
  const {
    disposition = null,
    contentType = 'application/octet-stream',
    acceptRanges = true,
    ignoreRange = false,
    rateKbps = 0,
    etag = null,
    lastModified = null,
    extraHeaders = {},
    note = '',
    origin = 'main',
    record = true,
  } = opts;

  const headers = {
    'Content-Type': contentType,
    'Cache-Control': 'no-store',
    ...(disposition ? { 'Content-Disposition': disposition } : {}),
    ...(etag ? { ETag: etag } : {}),
    ...(lastModified ? { 'Last-Modified': lastModified } : {}),
    ...(acceptRanges ? { 'Accept-Ranges': 'bytes' } : {}),
    ...extraHeaders,
  };

  let start = 0;
  let end = meta.size - 1;
  let status = 200;
  const rangeHeader = req.headers.range;
  if (acceptRanges && !ignoreRange && rangeHeader) {
    const m = /^bytes=(\d*)-(\d*)$/.exec(String(rangeHeader).trim());
    if (m) {
      if (m[1] === '') {
        const suffix = Number(m[2]);
        start = Math.max(0, meta.size - suffix);
        end = meta.size - 1;
      } else {
        start = Number(m[1]);
        end = m[2] ? Math.min(Number(m[2]), meta.size - 1) : meta.size - 1;
      }
      if (!Number.isFinite(start) || !Number.isFinite(end) || start > end || start >= meta.size) {
        res.writeHead(416, { 'Content-Range': `bytes */${meta.size}`, ...headers, 'Content-Length': 0 });
        if (record) recordReq(req, 416, 0, note || 'Range 越界', origin);
        res.end();
        return;
      }
      status = 206;
      headers['Content-Range'] = `bytes ${start}-${end}/${meta.size}`;
    }
  }

  const len = meta.size === 0 ? 0 : end - start + 1;
  headers['Content-Length'] = len;
  res.writeHead(status, headers);
  if (record) recordReq(req, status, len, note || (ignoreRange && rangeHeader ? '无视 Range 返回完整 200' : ''), origin);
  if (req.method === 'HEAD' || len === 0) {
    res.end();
    return;
  }
  await streamBuf(res, meta.buf, start, len, rateKbps);
}

/* ======================= 页面 HTML ======================= */

const esc = (s) => String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const fmtSize = (n) => {
  if (n === 0) return '0 B';
  if (n >= MB) return `${(n / MB).toFixed(n % MB === 0 ? 0 : 1)} MB`;
  if (n >= KB) return `${(n / KB).toFixed(n % KB === 0 ? 0 : 1)} KB`;
  return `${n} B`;
};

// 每个用例：{ title, href, expect, note, payload?, method?, tag?, page? }
const cross = (p) => `${CROSS_BASE}${p}`;

const GROUPS = [
  {
    title: '一、基础直链与文件名解析',
    desc: '测试正常下载、Content-Disposition 各种写法、URL 末段临时名 / URL 编码 / 路径穿越净化 / 同名自动编号。',
    items: [
      {
        title: '标准附件（Content-Disposition 指定名称）',
        href: '/files/report.pdf',
        tag: '直链',
        payload: P.report,
        expect: '下载为 report.pdf（2 MB），支持 Range 分段',
        note: '最基础场景：响应头 attachment; filename="report.pdf"。',
      },
      {
        title: '无 Content-Disposition，用 URL 末段',
        href: '/files/archive.zip',
        tag: '直链',
        payload: P.archive,
        expect: '下载为 archive.zip（1.5 MB）',
        note: '服务器只给 Content-Type，文件名应从 URL /files/archive.zip 推断。',
      },
      {
        title: 'URL 是临时名 driverdownload，真名在响应头（回归用例）',
        href: '/getfile/driverdownload',
        tag: '文件名',
        payload: P.installer,
        expect: '下载为 Installer.exe（2 MB），不能是 driverdownload',
        note: '旧问题复现：URL 末段没有扩展名，真实文件名来自 Content-Disposition。',
      },
      {
        title: 'RFC 5987 中文文件名 filename*=UTF-8\'\'…',
        href: '/dl/encoded-name',
        tag: '文件名',
        payload: P.encodedName,
        contentDisposition: "attachment; filename*=UTF-8''%E6%B5%8B%E8%AF%95-%E5%AE%89%E8%A3%85%E5%8C%85.zip",
        expect: '下载为 测试-安装包.zip（1 MB）',
        note: '标准编码中文名；同时出现编码名与普通 filename 时应优先正确解码。',
      },
      {
        title: '畸形单引号 filename*（Don\'t.pdf 回归）',
        href: '/dl/encoded-apostrophe',
        tag: '文件名',
        payload: P.apostrophe,
        contentDisposition: "attachment; filename*=UTF-8''Don't.pdf",
        expect: "下载为 Don't.pdf（512 KB），不能截成 t.pdf",
        note: '扩展/旧解析器遇到畸形 filename* 时容易只取最后一个单引号后的部分。',
      },
      {
        title: '逗号 + 尾部裸 disposition（attachment; filename="…", inline）',
        href: '/dl/comma-and-trailing',
        tag: '文件名',
        payload: P.comma,
        contentDisposition: 'attachment; filename="report-final.pdf", inline',
        expect: '下载为 report-final.pdf（512 KB）',
        note: '回归用例：逗号后不是新参数而是裸 inline，不能把文件名截断或丢掉。',
      },
      {
        title: '文件名内含分号与空格',
        href: '/dl/quoted-semicolon',
        tag: '文件名',
        payload: P.quoted,
        contentDisposition: 'attachment; filename="report;final (v2).pdf"',
        expect: '下载为 report;final (v2).pdf（512 KB）',
        note: '引号内的分号不是参数分隔符。',
      },
      {
        title: 'URL 编码路径 %20 → 空格',
        href: '/files/My%20File.zip',
        tag: '文件名',
        payload: P.urlDecode,
        expect: '下载为 My File.zip（1 MB，URL 解码后的名字）',
        note: '无 Content-Disposition，文件名从 URL 解码：My%20File.zip → My File.zip。',
      },
      {
        title: '同名重复下载自动编号（点两次）',
        href: '/files/duplicate.bin',
        tag: '重名',
        payload: P.duplicate,
        expect: '第一次 duplicate.bin，第二次 duplicate (1).bin …（不覆盖原文件）',
        note: '连续点两次或在同目录已有同名文件时验证自动改名。',
      },
      {
        title: '路径穿越文件名净化（../../evil.bin）',
        href: '/dl/traversal',
        tag: '安全',
        payload: P.traversal,
        contentDisposition: 'attachment; filename="../../evil.bin"',
        expect: '文件仍落在下载目录内，文件名被净化，不逃逸到上级目录',
        note: '检查下载器不会把 ../ 当真实路径写出去。',
      },
      {
        title: 'HTML 内容 + attachment（伪装成页面的下载）',
        href: '/dl/html-attachment',
        tag: '安全',
        payload: HTML_META,
        expect: '下载为 masked-page.html，不被浏览器当页面渲染',
        note: '响应 Content-Type 是 text/html，但带 attachment，应作为文件下载。',
      },
      {
        title: '0 字节文件',
        href: '/empty/zero-byte',
        tag: '边界',
        payload: P.empty,
        expect: '正常完成 0 字节的 empty.bin',
        note: '验证空文件不会卡在 0% / 报错。',
      },
    ],
  },
  {
    title: '二、重定向',
    desc: '302 跳转后的文件名、相对跳转、跨源跳转（应剥离 Cookie/Referer 等敏感头）、循环跳转与跳转后 404。',
    items: [
      {
        title: '同源 302 跳转到真实文件',
        href: '/redir/same-origin',
        tag: '302',
        payload: P.report,
        expect: '最终下载为 report.pdf',
        note: '302 → /files/report.pdf，同源 Cookie/Referer 可继续携带。',
      },
      {
        title: '相对路径跳转（../files/archive.zip）',
        href: '/redir/relative',
        tag: '302',
        payload: P.archive,
        expect: '最终下载为 archive.zip',
        note: 'Location 是相对路径，客户端需正确解析。',
      },
      {
        title: '跳转到临时名地址，再由响应头给真名',
        href: '/redir/temp-to-real',
        tag: '302',
        payload: P.installer,
        expect: '最终下载为 Installer.exe，而不是 driverdownload 或 redir',
        note: '302 → /getfile/driverdownload → Content-Disposition: Installer.exe。',
      },
      {
        title: '跨源跳转（127.0.0.1 → 127.0.0.2）：验证敏感头剥离',
        href: '/redir/cross-origin',
        tag: '跨源',
        payload: P.cross,
        expect: '下载为 cross-origin-target.bin；跨源目标不应收到 Cookie/Referer/Authorization',
        note: '先在顶部点击「设置测试 Cookie」，下载后看页面下方「跨源收到请求头」面板：原始请求有 Cookie，跨源目标应一个都没有。',
      },
      {
        title: '重定向循环（应快速报错，不卡死）',
        href: '/redir/loop',
        tag: '异常',
        expect: '提示重定向次数过多 / 无法下载，不无限卡住',
        note: '302 → 自己。浏览器直接点可能显示 ERR_TOO_MANY_REDIRECTS；复制到客户端可看到提示。',
      },
      {
        title: '超过 10 跳的重定向链（12 跳）',
        href: '/redir/too-many?n=0',
        tag: '异常',
        expect: '客户端提示重定向次数过多（达到上限后停止）',
        note: '逐跳 302，共 12 跳，超过客户端的 10 跳上限应明确失败。',
      },
      {
        title: '跳转后目标 404',
        href: '/redir/target-404',
        tag: '异常',
        expect: '提示 404 / 下载失败，不留下假完成文件',
        note: '302 → /errors/404。',
      },
    ],
  },
  {
    title: '三、Range / 分段 / 长度 / 限速',
    desc: '多连接分段下载、服务端不支持或谎报 Range、无 Content-Length（chunked）、大文件与慢速续传。',
    items: [
      {
        title: '支持 Range，8 连接分段（8 MB）',
        href: '/range/supported',
        tag: 'Range',
        payload: P.range,
        expect: '8 连接并行分段，下载为 range-supported.bin（8 MB）；请求日志应有多条 206',
        note: '验证连接铺满与分段正确性；用下方日志面板可看到 Range 请求。',
      },
      {
        title: '服务端谎称支持 Range 但无视 Range（始终 200 全量）',
        href: '/range/ignored',
        tag: 'Range',
        payload: P.ignored,
        expect: '只下载一份完整文件（2 MB），不能重复流量/拼接错误',
        note: '响应头带 Accept-Ranges: bytes，但对 Range 请求仍返回 200+完整内容；客户端应退回单连接。',
      },
      {
        title: '无 Content-Length（Transfer-Encoding: chunked）',
        href: '/chunked/stream',
        tag: '边界',
        payload: P.chunked,
        expect: '单连接顺序下载，完成后显示 chunked-stream.bin（768 KB / 768 KB）',
        note: '未知总长度路径：不能因为不知道总大小就卡在 0 B / 0 B。',
      },
      {
        title: '每连接限速 256 KB/s（4 MB，观察多连接加速）',
        href: '/range/slow',
        tag: '限速',
        payload: P.slow,
        expect: '8 连接约 2 秒完成；若改成 1 连接约 16 秒',
        note: '可在客户端「新建下载」调整连接数对比；也适合观察进度条/速度刷新。',
      },
      {
        title: '64 MB 大文件（分段 + 进度 + 收尾刷盘）',
        href: '/range/large',
        tag: '大文件',
        payload: P.big,
        expect: '下载为 large-64mb.bin，大小 67,108,864 字节，SHA-256 与下方自检一致',
        note: '较大文件请测试完自行删除，避免占磁盘。',
      },
      {
        title: '暂停 / 继续续传（稳定 ETag + 限速 64 KB/s，4 MB）',
        href: '/resume/stable',
        tag: '续传',
        payload: P.stable,
        expect: '下载中暂停几秒再继续：应从断点续传（日志出现 Range 起始位置 > 0 的 206），最终文件哈希正确',
        note: '单连接约 64 秒、8 连接约 8 秒，留足暂停时间；暂停后可在列表点继续。',
      },
      {
        title: '续传时远端内容变化（先暂停 → 点顶部「切换远端版本」→ 继续）',
        href: '/resume/volatile',
        tag: '续传',
        payload: P.volatileV1,
        extraPayloads: [P.volatileV2],
        expect: '继续时发现 ETag 变化，不把新旧内容拼成损坏文件（应重新下载或明确失败提示）',
        note: '操作顺序：点链接开始 → 很快暂停 → 页面顶部点「切换远端版本」→ 客户端点继续。切换后内容变为 3 MB 的另一份载荷。',
      },
    ],
  },
  {
    title: '四、Cookie / Referer / Authorization / 错误码',
    desc: '鉴权与防盗链、常见 HTTP 错误提示。需求 Cookie 的用例请先点顶部「设置测试 Cookie」。',
    items: [
      {
        title: '需要 Cookie 的下载（无 Cookie 返回 403）',
        href: '/auth/cookie',
        tag: 'Cookie',
        payload: P.cookie,
        expect: '点击前先设置测试 Cookie：成功下载 cookie-protected.bin；清除 Cookie 后再点应 403 并提示',
        note: '验证浏览器扩展默认带 Cookie 的链路（chrome.cookies → 客户端 Cookie 头）。',
      },
      {
        title: '防盗链：需要来自 /referer-page 的 Referer',
        href: '/auth/referer-target',
        tag: 'Referer',
        payload: P.referer,
        expect: '在防盗链页面内点击成功（referer-protected.bin）；直接点此链接/粘贴到客户端应 403',
        note: '也可点顶部「打开防盗链页面」进入页面再点按钮。',
      },
      {
        title: '需要 Authorization: Basic dXNlcjpwYXNz（user:pass）',
        href: '/auth/basic',
        tag: 'Basic',
        payload: P.cookie,
        expect: '带正确 Authorization 头可下载 basic-protected.bin；直接点链接返回 401 并给出提示',
        note: '浏览器普通点击不会自动带 Authorization；可用接口/脚本带 header 验证，或点此确认 401 提示是否清晰。',
      },
      {
        title: '400 Bad Request',
        href: '/errors/400',
        tag: '错误',
        expect: '提示请求无效 / 失败，不卡住',
        note: '建议复制链接粘贴到客户端测试；浏览器直接点只会显示文字页。',
      },
      {
        title: '401 Unauthorized',
        href: '/errors/401',
        tag: '错误',
        expect: '提示未授权/请确认已登录（或扩展权限）',
        note: '无 WWW-Authenticate，避免浏览器弹原生登录框。',
      },
      {
        title: '403 Forbidden',
        href: '/errors/403',
        tag: '错误',
        expect: '提示 403 无权限（可能登录失效 / 防盗链 / Cookie 未带上）',
        note: '验证 403 提示是否为中文可操作指引。',
      },
      {
        title: '404 Not Found',
        href: '/errors/404',
        tag: '错误',
        expect: '提示 404 资源不存在',
        note: '',
      },
      {
        title: '429 Too Many Requests',
        href: '/errors/429',
        tag: '错误',
        expect: '提示请求过多 / 失败，不写坏文件',
        note: '',
      },
      {
        title: '500 Internal Server Error',
        href: '/errors/500',
        tag: '错误',
        expect: '提示服务器错误，不留下假完成文件',
        note: '',
      },
    ],
  },
  {
    title: '五、网络异常 / 慢响应',
    desc: '模拟首字节很慢、传输中连接被掐断。用于验证等待、重试与续传。',
    items: [
      {
        title: '响应头延迟 3 秒（慢站点）',
        href: '/delay/headers',
        tag: '慢响应',
        payload: P.slowHeaders,
        expect: '点击后等待约 3 秒才开始下载，界面保持响应不卡死，最终 success',
        note: '测连接超时/等待态；文件 512 KB。',
      },
      {
        title: '传输中途断开一次（自动重试/续传，2 MB）',
        href: '/flaky/drop-once',
        tag: '异常',
        payload: P.flaky,
        expect: '首次请求发出部分数据后断线，客户端应自动重试并完整下载 flaky-drop-once.bin（SHA-256 正确）',
        note: '每个重置周期只断一次；可在顶部点「重置断线计数」重复测试。',
      },
    ],
  },
];

/* ======================= HTTP 路由处理 ======================= */

function cookieHasTest(req) {
  return String(req.headers.cookie || '').includes(`${COOKIE_NAME}=${COOKIE_VALUE}`);
}

function htmlPage(title, body) {
  return `<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8"><title>${esc(title)}</title>
<meta name="viewport" content="width=device-width,initial-scale=1">
<style>
  body{margin:0;background:#12121c;color:#e9e9f2;font-family:"Microsoft YaHei UI","Segoe UI",system-ui,sans-serif;padding:40px;line-height:1.6}
  .card{max-width:760px;margin:0 auto;background:#1c1c2a;border:1px solid #33334a;border-radius:14px;padding:24px 28px}
  h1{margin:0 0 8px;font-size:20px}
  p.muted{color:#9c9cb5}
  a.btn{display:inline-block;margin-top:12px;background:#7c6bf5;color:#fff;text-decoration:none;padding:10px 18px;border-radius:9px;font-weight:600}
  a.btn:hover{background:#8f80ff}
  code{background:#2a2a3c;padding:2px 6px;border-radius:5px}
  a{color:#a99bff}
  ol{padding-left:22px}
</style></head><body>${body}</body></html>`;
}

function renderRefererPage() {
  return htmlPage('防盗链测试页面', `
<div class="card">
  <h1>防盗链 / Referer 测试页面</h1>
  <p class="muted">本页地址是 <code>/referer-page</code>。下面的目标链接要求请求头 Referer 包含 <code>/referer-page</code>。</p>
  <ol>
    <li>确保浏览器扩展已启用并已启动海兔下载器客户端。</li>
    <li>点击下面按钮：浏览器会带 Referer=<code>本页 URL</code>，扩展将其作为 referrer 传给客户端，应当下载成功。</li>
    <li>若直接把目标 URL 粘贴到客户端「新建下载」，没有 Referer 应返回 403。</li>
  </ol>
  <p><a class="btn" href="/auth/referer-target">点击下载（带 Referer）</a></p>
  <p><a href="/">返回测试站首页</a></p>
</div>`);
}

function renderBatchPage() {
  const sameLinks = [1, 2, 3, 4, 5, 6]
    .map((i) => `<li><a href="/extension/batch/same-${i}.bin">同站文件 batch-same-${i}.bin（需要 Cookie）</a></li>`)
    .join('\n');
  return htmlPage('批量页面链接测试', `
<div class="card">
  <h1>「下载本页链接」批量测试页</h1>
  <p class="muted">本页含 <b>6 个同站链接</b>（需要 <code>test_cookie=secret123</code>）与 <b>2 个跨站链接</b>（127.0.0.2:${CROSS_PORT}，服务端记录是否收到 Cookie/Referer）。</p>
  <ol>
    <li>先在测试站首页点「设置测试 Cookie」（或把下方同站链接直接点开一次确认能下）。</li>
    <li>在本页空白处右键 → 海兔下载器 → <b>下载本页链接</b>（或扩展里的对应菜单）。</li>
    <li>预期：6 个同站文件全部成功（扩展只为同站链接收集 Cookie）；2 个跨站文件也应成功，但跨源目标收到的请求头里<b>没有 Cookie / Referer</b>。可回首页查看「跨源收到请求头」面板确认。</li>
  </ol>
  <h2 style="font-size:16px;margin-bottom:4px">同站链接（6 个）</h2>
  <ul>${sameLinks}</ul>
  <h2 style="font-size:16px;margin-bottom:4px">跨站链接（2 个，127.0.0.2:${CROSS_PORT}）</h2>
  <ul>
    <li><a href="${cross('/files/cross-link.bin?i=1')}">跨站文件 cross-link.bin?i=1</a></li>
    <li><a href="${cross('/files/cross-link.bin?i=2')}">跨站文件 cross-link.bin?i=2</a></li>
  </ul>
  <p style="margin-top:18px"><a href="/">返回测试站首页</a></p>
</div>`);
}

function renderDashboard() {
  // 为「下载结果自检」构建 hash 表：sha -> 标签列表
  const hashMap = new Map();
  for (const g of GROUPS) {
    for (const c of g.items) {
      for (const m of [c.payload, ...(c.extraPayloads || [])].filter(Boolean)) {
        if (!hashMap.has(m.sha256)) hashMap.set(m.sha256, { sha256: m.sha256, size: m.size, labels: [] });
        const entry = hashMap.get(m.sha256);
        if (!entry.labels.includes(c.title)) entry.labels.push(c.title);
      }
    }
  }
  const hashesJson = JSON.stringify([...hashMap.values()]).replace(/</g, '\\u003c');

  const groupsHtml = GROUPS.map((g) => {
    const cards = g.items.map((c) => {
      const m = c.payload;
      const hrefAttr = esc(c.href);
      const metaBits = [];
      if (m) {
        metaBits.push(`大小 <b>${fmtSize(m.size)}</b>（${m.size.toLocaleString('en-US')} 字节）`);
        metaBits.push(`SHA-256 <code title="${esc(m.sha256)}">${esc(m.sha256.slice(0, 16))}…</code>`);
      }
      const extra = c.extraPayloads?.length
        ? `<div class="meta">切换后内容 SHA-256：${c.extraPayloads.map((x) => `<code title="${esc(x.sha256)}">${esc(x.sha256.slice(0, 16))}…</code>`).join(' ')}</div>`
        : '';
      const actionLabel = c.href.includes('referer-page') ? '打开页面' : (c.href.includes('batch-links') ? '打开页面' : '点击链接');
      return `<article class="case">
        <div class="case-head"><h3>${esc(c.title)}</h3><span class="tag">${esc(c.tag || 'GET')}</span></div>
        <div class="expect"><span>预期：</span>${esc(c.expect)}</div>
        ${c.note ? `<div class="note">${esc(c.note)}</div>` : ''}
        <div class="meta">${metaBits.join(' · ')}</div>${extra}
        <div class="actions">
          <a class="btn" href="${hrefAttr}" ${c.newTab ? 'target="_blank" rel="noopener"' : ''}>${actionLabel}</a>
          <button type="button" class="btn ghost copy" data-href="${hrefAttr}">复制链接</button>
          <code class="href">${hrefAttr}</code>
        </div>
      </article>`;
    }).join('\n');
    return `<section class="group"><div class="group-head"><h2>${esc(g.title)}</h2><p>${esc(g.desc)}</p></div>${cards}</section>`;
  }).join('\n');

  return `<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>海兔下载器 · 下载链接测试站</title>
<style>
  :root{color-scheme:dark}
  *{box-sizing:border-box}
  body{margin:0;background:#101018;color:#e9e9f2;font-family:"Microsoft YaHei UI","Segoe UI",system-ui,sans-serif;line-height:1.55}
  .wrap{max-width:1180px;margin:0 auto;padding:28px 22px 80px}
  header.top{display:flex;flex-wrap:wrap;gap:16px;align-items:flex-start;justify-content:space-between}
  h1{margin:0 0 6px;font-size:24px}
  .sub{color:#9b9bb4;font-size:13px;max-width:780px}
  .badge{display:inline-block;padding:3px 10px;border-radius:999px;background:#23233a;color:#b9adff;font-size:12px;margin-right:6px}
  .toolbar{display:flex;flex-wrap:wrap;gap:8px;align-items:center;margin:18px 0 6px;padding:14px 16px;background:#191926;border:1px solid #2d2d44;border-radius:14px}
  .toolbar .status{font-size:12px;color:#9b9bb4;margin-left:auto}
  button{font-family:inherit;cursor:pointer}
  .btn{display:inline-flex;align-items:center;justify-content:center;gap:6px;border:1px solid #4a3fb8;background:#6d5cf0;color:#fff;text-decoration:none;padding:7px 14px;border-radius:9px;font-size:13px;font-weight:600;transition:.15s}
  .btn:hover{background:#7d6df7}
  .btn.ghost{background:transparent;color:#c9c2ff;border-color:#43436a}
  .btn.ghost:hover{background:#23233a}
  .btn.small{padding:5px 10px;font-size:12px;border-radius:8px}
  .btn.warn{background:#3a3150;border-color:#5a4aa0;color:#e6defc}
  .btn.warn:hover{background:#463b63}
  .cookie-on{color:#6ee7a8 !important}
  .cookie-off{color:#f3a06a !important}
  .group{margin-top:30px}
  .group-head h2{font-size:19px;margin:0 0 4px}
  .group-head p{margin:0 0 12px;color:#9b9bb4;font-size:13px}
  .case{background:#191926;border:1px solid #2c2c43;border-radius:14px;padding:14px 16px;margin-bottom:10px}
  .case-head{display:flex;align-items:center;justify-content:space-between;gap:10px}
  .case-head h3{font-size:15px;margin:0;font-weight:600}
  .tag{font-size:11px;padding:2px 8px;border-radius:999px;background:#252540;color:#a99bff;white-space:nowrap}
  .expect{font-size:13px;color:#cfe8d8;margin-top:8px}
  .expect span{color:#7fd3a5;font-weight:600}
  .note{font-size:12px;color:#9b9bb4;margin-top:4px}
  .meta{font-size:12px;color:#8e8ea8;margin-top:5px}
  .meta code,code{font-family:"Cascadia Mono",Consolas,monospace;font-size:11.5px;background:#24243a;padding:1px 5px;border-radius:4px;color:#c9c2ff}
  .actions{display:flex;flex-wrap:wrap;align-items:center;gap:8px;margin-top:10px}
  .actions .href{overflow-wrap:anywhere;color:#8e8ea8;background:transparent;padding:0}
  .panels{display:grid;grid-template-columns:1fr 1fr;gap:14px;margin-top:32px}
  @media (max-width:900px){.panels{grid-template-columns:1fr}}
  .panel{background:#191926;border:1px solid #2c2c43;border-radius:14px;padding:14px 16px;min-width:0}
  .panel h2{font-size:15px;margin:0 0 8px}
  .panel p.hint{font-size:12px;color:#9b9bb4;margin:0 0 8px}
  pre{max-height:260px;overflow:auto;background:#11111b;border:1px solid #29293e;border-radius:9px;padding:10px;font-family:"Cascadia Mono",Consolas,monospace;font-size:11.5px;color:#c6c6de;margin:8px 0 0;white-space:pre-wrap;overflow-wrap:anywhere}
  table.log{width:100%;border-collapse:collapse;font-size:11.5px;font-family:"Cascadia Mono",Consolas,monospace}
  table.log th,table.log td{text-align:left;padding:3px 6px;border-bottom:1px solid #26263c;vertical-align:top}
  table.log th{color:#8e8ea8;font-weight:500}
  .ok{color:#6ee7a8}.bad{color:#ff8f8f}.warn{color:#f3c56a}
  #verifyOut{margin-top:10px;font-size:13px}
  footer{margin-top:36px;color:#77778f;font-size:12px}
  a{color:#a99bff}
</style></head>
<body><div class="wrap">
<header class="top">
  <div>
    <h1>海兔下载器 · 下载链接测试站</h1>
    <div class="sub">本机回环测试站，覆盖各种下载链接/响应头/重定向/Range/鉴权/异常场景。使用方式：在已安装海兔下载器扩展的浏览器中打开本页并点击链接；或点「复制链接」粘贴到客户端「新建下载」。测试文件会在下载后保存到你的默认下载目录，测试完可自行删除。</div>
  </div>
  <div>
    <span class="badge">主站 http://127.0.0.1:${MAIN_PORT}</span>
    <span class="badge">跨源站 http://127.0.0.2:${CROSS_PORT}</span>
  </div>
</header>

<div class="toolbar">
  <button type="button" class="btn small" id="btnSetCookie">设置测试 Cookie</button>
  <button type="button" class="btn ghost small" id="btnClearCookie">清除 Cookie</button>
  <span class="status" id="cookieState">Cookie：检查中…</span>
  <span style="flex-basis:100%;height:0;margin:0"></span>
  <button type="button" class="btn ghost small" id="btnVolatile">切换远端版本</button>
  <span class="status" id="volatileState">远端版本：-</span>
  <button type="button" class="btn ghost small" id="btnResetFlaky">重置断线计数</button>
  <span class="status" id="flakyState">断线计数：-</span>
  <button type="button" class="btn ghost small" id="btnResetLog">清空请求日志</button>
  <a class="btn warn small" href="/referer-page" target="_blank" rel="noopener">打开防盗链页面</a>
  <a class="btn warn small" href="/extension/batch-links" target="_blank" rel="noopener">打开批量链接页面</a>
</div>

${groupsHtml}

<div class="panels">
  <section class="panel">
    <h2>请求日志（主站）</h2>
    <p class="hint">每 1.2 秒刷新。可观察 Range 请求、重试、状态码与 Cookie/Referer 是否带上。</p>
    <div style="max-height:300px;overflow:auto"><table class="log"><thead><tr><th>时间</th><th>路径</th><th>Range</th><th>头</th><th>状态</th><th>字节</th><th>备注</th></tr></thead><tbody id="logBody"><tr><td colspan="7" style="color:#77778f">加载中…</td></tr></tbody></table></div>
  </section>
  <section class="panel">
    <h2>跨源收到请求头（127.0.0.2:${CROSS_PORT}）</h2>
    <p class="hint">用于验证跨源跳转与批量跨站链接是否剥离了敏感头：正常应看不到 Cookie / Referer / Authorization。</p>
    <pre id="crossOut">加载中…</pre>
  </section>
</div>

<section class="panel" style="margin-top:14px">
  <h2>下载结果自检</h2>
  <p class="hint">选择刚下载的文件，在浏览器本地计算 SHA-256，并与测试站生成的各用例载荷比对（不会上传文件）。</p>
  <input type="file" id="verifyFile">
  <div id="verifyOut"></div>
</section>

<footer>测试站只监听本机回环地址，不访问外网。启动脚本：tools/test-site/start.cmd；命令行：node tools/test-site/server.mjs</footer>
</div>
<script>
window.__HASHES__ = ${hashesJson};
(function(){
  var CROSS_BASE = ${JSON.stringify(CROSS_BASE)};
  function $(id){ return document.getElementById(id); }
  function esc(s){ return String(s).replace(/[&<>"']/g, function(c){ return ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'})[c]; }); }

  // ── Cookie 状态与设置 ──
  function refreshCookie(){
    var has = document.cookie.indexOf(${JSON.stringify(COOKIE_NAME + '=' + COOKIE_VALUE)}) >= 0;
    var el = $('cookieState');
    el.textContent = has ? 'Cookie：已设置（test_cookie=secret123）' : 'Cookie：未设置（需要 Cookie 的用例请先点左侧按钮）';
    el.className = 'status ' + (has ? 'cookie-on' : 'cookie-off');
  }
  $('btnSetCookie').addEventListener('click', function(){
    document.cookie = ${JSON.stringify(COOKIE_NAME + '=' + COOKIE_VALUE)} + '; path=/; SameSite=Lax';
    refreshCookie();
  });
  $('btnClearCookie').addEventListener('click', function(){
    document.cookie = ${JSON.stringify(COOKIE_NAME + '=')} + '; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT';
    refreshCookie();
  });
  refreshCookie();

  // ── 状态 / 操作 ──
  async function refreshStatus(){
    try {
      var r = await fetch('/api/status', { cache: 'no-store' });
      var s = await r.json();
      $('volatileState').textContent = '远端版本：v' + s.volatileVersion + (s.volatileVersion === 1 ? '（原版）' : '（已切换，内容不同）');
      $('flakyState').textContent = '断线计数：' + (s.flakyDropped ? '已触发一次（再下载不会断）' : '未触发');
    } catch (e) { $('volatileState').textContent = '状态读取失败'; }
  }
  async function post(url){
    try { await fetch(url, { method: 'POST' }); } catch (e) { }
    refreshStatus();
  }
  $('btnVolatile').addEventListener('click', function(){ post('/api/volatile/toggle'); });
  $('btnResetFlaky').addEventListener('click', function(){ post('/api/reset-flaky'); });
  $('btnResetLog').addEventListener('click', function(){ post('/api/reset-log'); });
  refreshStatus();

  // ── 复制链接 ──
  document.querySelectorAll('button.copy').forEach(function(btn){
    btn.addEventListener('click', async function(){
      var rel = btn.getAttribute('data-href');
      var abs = new URL(rel, location.href).href;
      var ok = false;
      try { await navigator.clipboard.writeText(abs); ok = true; } catch (e) { }
      if (!ok) {
        var ta = document.createElement('textarea');
        ta.value = abs; document.body.appendChild(ta); ta.select();
        try { ok = document.execCommand('copy'); } catch (e) { }
        document.body.removeChild(ta);
      }
      var old = btn.textContent;
      btn.textContent = ok ? '已复制' : '复制失败';
      setTimeout(function(){ btn.textContent = old; }, 1200);
    });
  });

  // ── 主站请求日志 ──
  async function refreshLog(){
    try {
      var r = await fetch('/api/log', { cache: 'no-store' });
      var rows = await r.json();
      var body = $('logBody');
      if (!rows.length) {
        body.innerHTML = '<tr><td colspan="7" style="color:#77778f">暂无下载事件；点上面的链接试试</td></tr>';
        return;
      }
      var html = '';
      for (var i = rows.length - 1; i >= Math.max(0, rows.length - 24); i--) {
        var x = rows[i];
        var cls = x.status >= 400 ? 'bad' : (x.status === 206 ? 'ok' : (x.origin === 'cross' ? 'warn' : ''));
        var bits = [];
        if (x.cookie) bits.push('Cookie');
        if (x.referer) bits.push('Referer');
        if (x.authorization) bits.push('Auth');
        html += '<tr>'
          + '<td>' + esc(x.t) + '</td>'
          + '<td>' + (x.origin === 'cross' ? '[跨源] ' : '') + esc(x.path) + '</td>'
          + '<td>' + esc(x.range || '-') + '</td>'
          + '<td>' + esc(bits.join(' ') || '-') + '</td>'
          + '<td class="' + cls + '">' + x.status + '</td>'
          + '<td>' + x.bytes + '</td>'
          + '<td>' + esc(x.note || '') + '</td>'
          + '</tr>';
      }
      body.innerHTML = html;
    } catch (e) {
      $('logBody').innerHTML = '<tr><td colspan="7" class="bad">日志读取失败</td></tr>';
    }
  }
  refreshLog();
  setInterval(refreshLog, 1200);

  // ── 跨源收到请求头 ──
  async function refreshCross(){
    try {
      var r = await fetch(CROSS_BASE + '/api/last-headers', { cache: 'no-store' });
      var data = await r.json();
      var keys = Object.keys(data.last || {});
      if (!keys.length) { $('crossOut').textContent = '尚无跨源请求。点一下「跨源跳转」或批量跨站链接后再回来查看。'; return; }
      var lines = [];
      keys.slice(-6).reverse().forEach(function(k){
        var e = data.last[k];
        var h = e.headers || {};
        lines.push('[' + e.time + '] ' + k);
        lines.push('  Cookie      : ' + (h.cookie || '（未收到 ✓）'));
        lines.push('  Referer     : ' + (h.referer || '（未收到 ✓）'));
        lines.push('  Authorization: ' + (h.authorization || '（未收到 ✓）'));
        lines.push('  User-Agent  : ' + (h['user-agent'] || '-'));
      });
      $('crossOut').textContent = lines.join('\\n');
    } catch (e) {
      $('crossOut').textContent = '读取跨源记录失败（请确认测试站仍在运行且端口 ${CROSS_PORT} 可访问）';
    }
  }
  refreshCross();
  setInterval(refreshCross, 1500);

  // ── 下载结果自检 ──
  $('verifyFile').addEventListener('change', async function(ev){
    var file = ev.target.files && ev.target.files[0];
    var out = $('verifyOut');
    if (!file) { out.textContent = ''; return; }
    out.textContent = '正在计算 SHA-256…';
    try {
      var buf = await file.arrayBuffer();
      var digest = await crypto.subtle.digest('SHA-256', buf);
      var hex = Array.from(new Uint8Array(digest)).map(function(b){ return b.toString(16).padStart(2, '0'); }).join('');
      var hit = null;
      for (var i = 0; i < window.__HASHES__.length; i++) {
        if (window.__HASHES__[i].sha256 === hex) { hit = window.__HASHES__[i]; break; }
      }
      if (hit) {
        out.innerHTML = '<span class="ok">✓ 大小与 SHA-256 匹配测试载荷</span>：' + file.size.toLocaleString('en-US') + ' 字节<br><span style="color:#9b9bb4">对应测试：' + esc(hit.labels.join('；')) + '</span><br><code>' + hex + '</code>';
      } else {
        out.innerHTML = '<span class="warn">未匹配到预置载荷</span>（可能是远端版本切换后的 v2，或文件被改名/改动）<br>文件：' + esc(file.name) + '，' + file.size.toLocaleString('en-US') + ' 字节<br><code>' + hex + '</code>';
      }
    } catch (e) {
      out.innerHTML = '<span class="bad">计算失败：' + esc(e.message || e) + '</span>（需要通过 http://127.0.0.1:${MAIN_PORT}/ 打开本页）';
    }
  });
})();
</script>
</body></html>`;
}

/* ======================= 主站路由 ======================= */

async function handleMain(req, res) {
  let url;
  try { url = new URL(req.url, `http://${req.headers.host || MAIN_HOST + ':' + MAIN_PORT}`); }
  catch { sendText(res, req, 400, '无法解析 URL'); return; }
  let pathname;
  try { pathname = decodeURIComponent(url.pathname); }
  catch { sendText(res, req, 400, 'URL 编码非法'); return; }

  const method = req.method || 'GET';
  const isGetHead = method === 'GET' || method === 'HEAD';

  // 页面与 API
  if (pathname === '/' || pathname === '/index.html') {
    if (!isGetHead) { sendText(res, req, 405, '仅支持 GET'); return; }
    const html = Buffer.from(renderDashboard(), 'utf8');
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Content-Length': html.length, 'Cache-Control': 'no-store' });
    res.end(method === 'HEAD' ? undefined : html);
    return;
  }
  if (pathname === '/favicon.ico') { res.writeHead(204); res.end(); return; }
  if (pathname === '/referer-page') {
    const html = Buffer.from(renderRefererPage(), 'utf8');
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Content-Length': html.length, 'Cache-Control': 'no-store' });
    res.end(html);
    return;
  }
  if (pathname === '/extension/batch-links') {
    const html = Buffer.from(renderBatchPage(), 'utf8');
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Content-Length': html.length, 'Cache-Control': 'no-store' });
    res.end(html);
    return;
  }
  if (pathname === '/api/status' && method === 'GET') {
    const body = Buffer.from(JSON.stringify({
      volatileVersion: state.volatileVersion,
      flakyDropped: state.flakyDropped,
      lastMainRedirectHeaders: state.lastMainRedirectHeaders,
    }), 'utf8');
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': body.length, 'Cache-Control': 'no-store' });
    res.end(body);
    return;
  }
  if (pathname === '/api/log' && method === 'GET') {
    const body = Buffer.from(JSON.stringify(requestLog), 'utf8');
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': body.length, 'Cache-Control': 'no-store' });
    res.end(body);
    return;
  }
  if (pathname === '/api/reset-log' && method === 'POST') {
    requestLog.length = 0;
    res.writeHead(200, { 'Content-Type': 'application/json', 'Content-Length': 11 });
    res.end('{"ok":true}');
    return;
  }
  if (pathname === '/api/reset-flaky' && method === 'POST') {
    state.flakyDropped = false;
    res.writeHead(200, { 'Content-Type': 'application/json', 'Content-Length': 11 });
    res.end('{"ok":true}');
    return;
  }
  if (pathname === '/api/volatile/toggle' && method === 'POST') {
    state.volatileVersion = state.volatileVersion === 1 ? 2 : 1;
    res.writeHead(200, { 'Content-Type': 'application/json', 'Content-Length': 11 });
    res.end('{"ok":true}');
    return;
  }

  if (!isGetHead) { sendText(res, req, 405, '测试站只接受 GET/HEAD（POST 仅用于 /api/*）'); return; }

  /* ---------- 一、基础直链 ---------- */
  if (pathname === '/files/report.pdf') {
    await servePayload(req, res, P.report, {
      disposition: 'attachment; filename="report.pdf"', contentType: 'application/pdf',
    });
    return;
  }
  if (pathname === '/files/archive.zip') {
    await servePayload(req, res, P.archive, { contentType: 'application/zip' });
    return;
  }
  if (pathname === '/getfile/driverdownload') {
    await servePayload(req, res, P.installer, {
      disposition: 'attachment; filename="Installer.exe"',
    });
    return;
  }
  if (pathname === '/dl/encoded-name') {
    await servePayload(req, res, P.encodedName, {
      disposition: "attachment; filename*=UTF-8''%E6%B5%8B%E8%AF%95-%E5%AE%89%E8%A3%85%E5%8C%85.zip",
      contentType: 'application/zip',
    });
    return;
  }
  if (pathname === '/dl/encoded-apostrophe') {
    await servePayload(req, res, P.apostrophe, {
      disposition: "attachment; filename*=UTF-8''Don't.pdf", contentType: 'application/pdf',
    });
    return;
  }
  if (pathname === '/dl/comma-and-trailing') {
    await servePayload(req, res, P.comma, {
      disposition: 'attachment; filename="report-final.pdf", inline', contentType: 'application/pdf',
    });
    return;
  }
  if (pathname === '/dl/quoted-semicolon') {
    await servePayload(req, res, P.quoted, {
      disposition: 'attachment; filename="report;final (v2).pdf"', contentType: 'application/pdf',
    });
    return;
  }
  if (pathname === '/files/My File.zip') {
    await servePayload(req, res, P.urlDecode, { contentType: 'application/zip' });
    return;
  }
  if (pathname === '/files/duplicate.bin') {
    await servePayload(req, res, P.duplicate, {
      disposition: 'attachment; filename="duplicate.bin"',
    });
    return;
  }
  if (pathname === '/dl/traversal') {
    await servePayload(req, res, P.traversal, {
      disposition: 'attachment; filename="../../evil.bin"',
    });
    return;
  }
  if (pathname === '/dl/html-attachment') {
    await servePayload(req, res, HTML_META, {
      disposition: 'attachment; filename="masked-page.html"', contentType: 'text/html; charset=utf-8',
    });
    return;
  }
  if (pathname === '/empty/zero-byte') {
    await servePayload(req, res, P.empty, {
      disposition: 'attachment; filename="empty.bin"',
    });
    return;
  }

  /* ---------- 二、重定向 ---------- */
  if (pathname === '/redir/same-origin') { redirect(res, req, '/files/report.pdf'); return; }
  if (pathname === '/redir/relative') { redirect(res, req, '../files/archive.zip'); return; }
  if (pathname === '/redir/temp-to-real') { redirect(res, req, '/getfile/driverdownload'); return; }
  if (pathname === '/redir/cross-origin') {
    state.lastMainRedirectHeaders = { time: nowText(), headers: { ...req.headers } };
    redirect(res, req, `${CROSS_BASE}/files/cross-origin-target.bin`, `跨源 -> ${CROSS_HOST}:${CROSS_PORT}`);
    return;
  }
  if (pathname === '/redir/loop') { redirect(res, req, '/redir/loop', '重定向循环'); return; }
  if (pathname === '/redir/too-many') {
    const n = Number(url.searchParams.get('n') || '0');
    if (!Number.isFinite(n) || n < 0) { sendText(res, req, 400, 'n 参数非法'); return; }
    if (n >= 12) {
      await servePayload(req, res, P.archive, {
        disposition: 'attachment; filename="too-many-final.bin"', contentType: 'application/zip',
        note: '12 跳后到达终点',
      });
      return;
    }
    redirect(res, req, `/redir/too-many?n=${n + 1}`, `第 ${n + 1} 跳`);
    return;
  }
  if (pathname === '/redir/target-404') { redirect(res, req, '/errors/404'); return; }

  /* ---------- 三、Range / 长度 / 限速 / 续传 ---------- */
  if (pathname === '/range/supported') {
    await servePayload(req, res, P.range, {
      disposition: 'attachment; filename="range-supported.bin"',
    });
    return;
  }
  if (pathname === '/range/ignored') {
    await servePayload(req, res, P.ignored, {
      disposition: 'attachment; filename="range-ignored.bin"',
      acceptRanges: true,
      ignoreRange: true,
    });
    return;
  }
  if (pathname === '/chunked/stream') {
    // 无 Content-Length：Node 自动使用 Transfer-Encoding: chunked
    const headers = {
      'Content-Type': 'application/octet-stream',
      'Content-Disposition': 'attachment; filename="chunked-stream.bin"',
      'Cache-Control': 'no-store',
    };
    res.writeHead(200, headers);
    recordReq(req, 200, P.chunked.size, '无 Content-Length（chunked）');
    if (method === 'HEAD') { res.end(); return; }
    const buf = P.chunked.buf;
    const step = 32 * 1024;
    for (let off = 0; off < buf.length; off += step) {
      if (res.destroyed) return;
      res.write(buf.subarray(off, Math.min(off + step, buf.length)));
      await sleep(12);
    }
    if (!res.destroyed) res.end();
    return;
  }
  if (pathname === '/range/slow') {
    await servePayload(req, res, P.slow, {
      disposition: 'attachment; filename="slow-segmented.bin"',
      rateKbps: 256,
    });
    return;
  }
  if (pathname === '/range/large') {
    await servePayload(req, res, P.big, {
      disposition: 'attachment; filename="large-64mb.bin"',
    });
    return;
  }
  if (pathname === '/resume/stable') {
    await servePayload(req, res, P.stable, {
      disposition: 'attachment; filename="resume-stable.bin"',
      acceptRanges: true,
      etag: '"stable-v1"',
      lastModified: 'Wed, 01 Jan 2025 00:00:00 GMT',
      rateKbps: 64,
    });
    return;
  }
  if (pathname === '/resume/volatile') {
    const v = state.volatileVersion;
    await servePayload(req, res, v === 1 ? P.volatileV1 : P.volatileV2, {
      disposition: 'attachment; filename="resume-volatile.bin"',
      acceptRanges: true,
      etag: `"volatile-v${v}"`,
      lastModified: v === 1 ? 'Wed, 01 Jan 2025 00:00:00 GMT' : 'Thu, 02 Jan 2025 00:00:00 GMT',
      rateKbps: 96,
      note: `远端版本 v${v}`,
    });
    return;
  }

  /* ---------- 四、鉴权与错误码 ---------- */
  if (pathname === '/auth/cookie') {
    if (!cookieHasTest(req)) {
      sendText(res, req, 403, '403：缺少 test_cookie=secret123。请回测试站首页点「设置测试 Cookie」后再试。', {}, '缺少测试 Cookie');
      return;
    }
    await servePayload(req, res, P.cookie, {
      disposition: 'attachment; filename="cookie-protected.bin"',
      note: 'Cookie 校验通过',
    });
    return;
  }
  if (pathname === '/auth/referer-target') {
    const ref = String(req.headers.referer || '');
    if (!ref.includes('/referer-page')) {
      sendText(res, req, 403, '403：缺少来自 /referer-page 的 Referer（防盗链拦截）。请在防盗链页面内点击下载按钮。', {}, 'Referer 不匹配');
      return;
    }
    await servePayload(req, res, P.referer, {
      disposition: 'attachment; filename="referer-protected.bin"',
      note: 'Referer 校验通过',
    });
    return;
  }
  if (pathname === '/auth/basic') {
    const want = 'Basic ' + Buffer.from('user:pass').toString('base64');
    if (req.headers.authorization !== want) {
      sendText(res, req, 401, '401：需要请求头 Authorization: Basic dXNlcjpwYXNz（user:pass）。普通浏览器点击不会自动携带该头。', {}, 'Basic 鉴权失败');
      return;
    }
    await servePayload(req, res, P.cookie, {
      disposition: 'attachment; filename="basic-protected.bin"',
      note: 'Basic 鉴权通过',
    });
    return;
  }
  const errorMap = {
    '/errors/400': [400, '400 Bad Request：测试站收到的请求无效。'],
    '/errors/401': [401, '401 Unauthorized：未授权，请确认已登录该站点并在扩展设置中允许访问；若刚更新过扩展请重新加载扩展。'],
    '/errors/403': [403, '403 Forbidden：拒绝访问（可能 Cookie/Referer 缺失或登录失效）。'],
    '/errors/404': [404, '404 Not Found：测试站上不存在这个资源。'],
    '/errors/429': [429, '429 Too Many Requests：请求过于频繁，请稍后再试。'],
    '/errors/500': [500, '500 Internal Server Error：测试站模拟的服务器内部错误。'],
  };
  if (errorMap[pathname]) {
    const [status, message] = errorMap[pathname];
    sendText(res, req, status, message, { 'X-Test-Error': String(status) }, `模拟 ${status}`);
    return;
  }

  /* ---------- 五、网络异常 ---------- */
  if (pathname === '/delay/headers') {
    await sleep(3000);
    if (res.destroyed) return;
    await servePayload(req, res, P.slowHeaders, {
      disposition: 'attachment; filename="delayed-headers.bin"',
      note: '响应头延迟 3 秒',
    });
    return;
  }
  if (pathname === '/flaky/drop-once') {
    const rangeHeader = String(req.headers.range || '');
    // 允许 0-0 探针请求（分段引擎的 Range 校验）正常通过，不算"首次断线"
    const isProbe = /^bytes=0-0$/.test(rangeHeader.trim());
    if (!isProbe && !state.flakyDropped && method === 'GET') {
      state.flakyDropped = true;
      const headers = {
        'Content-Type': 'application/octet-stream',
        'Content-Disposition': 'attachment; filename="flaky-drop-once.bin"',
        'Content-Length': P.flaky.size,
        'Accept-Ranges': 'bytes',
        'Cache-Control': 'no-store',
      };
      res.writeHead(200, headers);
      recordReq(req, 200, 384 * 1024, '模拟断线（只发 384 KB 后掐断）');
      const partial = P.flaky.buf.subarray(0, 384 * 1024);
      let off = 0;
      const chunk = 64 * 1024;
      const t = setInterval(() => {
        if (res.destroyed) { clearInterval(t); return; }
        if (off < partial.length) {
          res.write(partial.subarray(off, Math.min(off + chunk, partial.length)));
          off += chunk;
        } else {
          clearInterval(t);
          try { res.destroy(); } catch { }
        }
      }, 15);
      return;
    }
    await servePayload(req, res, P.flaky, {
      disposition: 'attachment; filename="flaky-drop-once.bin"',
      note: isProbe ? 'Range 校验探针' : '断线后的重试/续传',
    });
    return;
  }

  /* ---------- 批量页面链接 ---------- */
  if (/^\/extension\/batch\/same-\d+\.bin$/.test(pathname)) {
    const n = pathname.match(/same-(\d+)\.bin/)[1];
    if (!cookieHasTest(req)) {
      sendText(res, req, 403, `403：同站批量链接 same-${n}.bin 需要 test_cookie=secret123（请先在首页设置 Cookie）`, {}, '同站批量缺少 Cookie');
      return;
    }
    await servePayload(req, res, P.batch, {
      disposition: `attachment; filename="batch-same-${n}.bin"`,
      note: `同站批量链接 #${n}`,
    });
    return;
  }

  sendText(res, req, 404, '404：测试站没有这个路径。可返回首页查看所有测试链接：/', {}, '未匹配路径');
}

/* ======================= 跨源站（127.0.0.2） ======================= */

const crossLast = {};

function recordCrossHeaders(req) {
  const key = req.url || '/';
  crossLast[key] = { time: nowText(), headers: { ...req.headers } };
  const keys = Object.keys(crossLast);
  if (keys.length > 30) delete crossLast[keys[0]];
}

async function handleCross(req, res) {
  let url;
  try { url = new URL(req.url, CROSS_BASE); }
  catch { res.writeHead(400); res.end(); return; }
  const pathname = url.pathname;
  const isGetHead = req.method === 'GET' || req.method === 'HEAD';

  // 给首页看板跨源读取"最近收到的请求头"（带 CORS）
  if (pathname === '/api/last-headers' && req.method === 'GET') {
    const body = Buffer.from(JSON.stringify({ last: crossLast }), 'utf8');
    res.writeHead(200, {
      'Content-Type': 'application/json; charset=utf-8',
      'Content-Length': body.length,
      'Cache-Control': 'no-store',
      'Access-Control-Allow-Origin': '*',
    });
    res.end(body);
    return;
  }
  if (req.method === 'OPTIONS') {
    res.writeHead(204, {
      'Access-Control-Allow-Origin': '*',
      'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
      'Access-Control-Allow-Headers': '*',
      'Content-Length': 0,
    });
    res.end();
    return;
  }
  if (!isGetHead) { res.writeHead(405); res.end(); return; }

  if (pathname === '/files/cross-origin-target.bin') {
    recordCrossHeaders(req);
    await servePayload(req, res, P.cross, {
      disposition: 'attachment; filename="cross-origin-target.bin"',
      origin: 'cross',
      note: '跨源跳转目标',
    });
    return;
  }
  if (pathname === '/files/cross-link.bin') {
    recordCrossHeaders(req);
    await servePayload(req, res, P.batchCross, {
      disposition: 'attachment; filename="cross-link.bin"',
      origin: 'cross',
      note: '批量跨站链接',
    });
    return;
  }
  if (pathname === '/files/cross-origin-small.bin') {
    recordCrossHeaders(req);
    await servePayload(req, res, P.batchCross, {
      disposition: 'attachment; filename="cross-origin-small.bin"',
      origin: 'cross',
    });
    return;
  }
  sendText(res, req, 404, '跨源测试站 404', {}, '跨源未匹配路径', 'cross');
}

/* ======================= 启动 ======================= */

function listen(server, port, host, label) {
  return new Promise((resolve, reject) => {
    server.once('error', (err) => {
      if (err.code === 'EADDRINUSE') {
        reject(new Error(`${label}端口 ${port} 已被占用。可能测试站已在运行，直接打开 http://${MAIN_HOST}:${MAIN_PORT}/ 即可；或关闭占用进程后重试。`));
      } else reject(err);
    });
    server.listen(port, host, () => resolve());
  });
}

const mainServer = http.createServer((req, res) => {
  handleMain(req, res).catch((err) => {
    if (!res.headersSent) {
      try { sendText(res, req, 500, `测试站内部错误：${err && err.message ? err.message : err}`); }
      catch { try { res.writeHead(500); res.end(); } catch { } }
    } else {
      try { res.destroy(); } catch { }
    }
  });
});
const crossServer = http.createServer((req, res) => {
  handleCross(req, res).catch(() => { try { res.destroy(); } catch { } });
});
mainServer.keepAliveTimeout = 5000;
crossServer.keepAliveTimeout = 5000;

try {
  await listen(mainServer, MAIN_PORT, MAIN_HOST, '主站');
  await listen(crossServer, CROSS_PORT, CROSS_HOST, '跨源站');
} catch (err) {
  console.error(err.message);
  process.exit(1);
}

console.log('==============================================================');
console.log(' 海兔下载器 · 下载链接测试站已启动');
console.log(` 首页（浏览器打开）： http://${MAIN_HOST}:${MAIN_PORT}/`);
console.log(` 跨源站（自动使用）： http://${CROSS_HOST}:${CROSS_PORT}/`);
console.log(' 需要 Cookie 的用例：先在首页点击「设置测试 Cookie」');
console.log(' 按 Ctrl+C 停止测试站');
console.log('==============================================================');
