/** 扩展与客户端通信层：超时必须覆盖响应体读取（EXT-M6）。 */

import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { ping } from '../lib/api.js';

test('ping：响应头已返回但正文卡住时仍在超时内失败', async () => {
  const server = http.createServer((req, res) => {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.write('{"ok":');   // 只发一半正文，故意不 end
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const port = server.address().port;
  try {
    const started = Date.now();
    await assert.rejects(
      () => ping(`http://127.0.0.1:${port}`, 150),
      (e) => e && (e.code === 'offline' || e.code === 'bad-body'),
    );
    const elapsed = Date.now() - started;
    assert.ok(elapsed < 2000, `正文卡住时 ping 没有按超时返回（耗时 ${elapsed}ms）`);
  } finally {
    await new Promise((r) => { try { server.closeAllConnections?.(); } catch { } server.close(r); });
  }
});
