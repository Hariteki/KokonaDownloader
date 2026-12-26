/** 与控制台通信的薄封装：只管超时、密钥头、错误归类，不做业务判断。 */

export const TIMEOUT_PING = 1500;
export const TIMEOUT_KEY = 2500;
// 为什么是 15s：POST /api/download 在返回 gid 之前会同步做一次文件名预解析（ShouldPreresolve 对普通链接
// 基本都成立），其每跳 HTTP 超时是 6s（见 RemoteNameResolver 的 HttpClient.Timeout）。5s 必然比客户端慢路径
// 更早 abort → 判 offline / 恢复浏览器下载，而客户端线程仍在探测并可能建任务，两边同下同一文件。
// 为什么不会拖慢「离线」判定：客户端没启动时是连接被拒绝，fetch 立刻失败，不依赖这个计时器。
// 代价：客户端在跑但目标站点响应极慢时，浏览器下载最多被压住 15s 才回退。
export const TIMEOUT_DOWNLOAD = 15000;

class ApiError extends Error {
  constructor(code, message, status) {
    super(message);
    this.code = code;
    this.status = status;
  }
}

/**
 * 带超时的请求：计时器覆盖 **fetch + 响应体读取** 全流程（EXT-M6）。
 * 只在收到响应头后清计时器会让正文卡住时永久挂起；这里由调用方传入 consume，
 * consume 结束后（成功或抛错）才清计时器。
 */
async function withTimeout(url, options, ms, consume) {
  const ctrl = new AbortController();
  const timer = setTimeout(() => ctrl.abort(), ms);
  try {
    const resp = await fetch(url, Object.assign({}, options, { signal: ctrl.signal }));
    return consume ? await consume(resp) : resp;
  } finally {
    clearTimeout(timer);
  }
}

function offline() {
  return new ApiError('offline', '无法连接到海兔客户端');
}

/** 探活（免鉴权）。返回版本号字符串。 */
export async function ping(base, timeoutMs = TIMEOUT_PING) {
  let out;
  try {
    out = await withTimeout(base + '/api/ping', { method: 'GET' }, timeoutMs, async (resp) => {
      if (!resp.ok) return { ok: false, status: resp.status };
      let body;
      try { body = await resp.json(); } catch { throw new ApiError('bad-body', '意外的 ping 响应'); }
      return { ok: true, body };
    });
  } catch (e) {
    if (e instanceof ApiError) throw e;
    throw offline();
  }
  if (!out.ok) throw new ApiError('http', 'HTTP ' + out.status, out.status);
  if (!out.body || out.body.ok !== true) throw new ApiError('bad-body', '意外的 ping 响应');
  return String(out.body.version || '');
}

/** 校验密钥：/api/stats 需要正确密钥，401 即密钥错。 */
export async function verifyKey(base, secret) {
  let resp;
  try {
    resp = await withTimeout(base + '/api/stats', {
      method: 'GET',
      headers: { 'X-Kokona-Secret': secret || '' },
    }, TIMEOUT_KEY);
  } catch {
    throw offline();
  }
  if (resp.status === 401) throw new ApiError('unauthorized', '连接密钥错误', 401);
  if (!resp.ok) throw new ApiError('http', '客户端返回 HTTP ' + resp.status, resp.status);
  return true;
}

/** 读取客户端设置（用于"以客户端为准"的拦截开关）。 */
export async function getSettings(base, secret) {
  try {
    return await withTimeout(base + '/api/settings', {
      method: 'GET',
      headers: { 'X-Kokona-Secret': secret || '' },
    }, TIMEOUT_KEY, async (resp) => {
      if (!resp.ok) throw new ApiError('http', 'HTTP ' + resp.status, resp.status);
      try { return await resp.json(); } catch { return null; }
    });
  } catch (e) {
    if (e instanceof ApiError) throw e;
    throw offline();
  }
}

/** 写客户端设置（PATCH 子集）。扩展里「一键开关接管」用它把 interceptBrowserDownloads 落回客户端。 */
export async function patchSettings(base, secret, patch) {
  try {
    return await withTimeout(base + '/api/settings', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-Kokona-Secret': secret || '',
      },
      body: JSON.stringify(patch || {}),
    }, TIMEOUT_KEY, async (resp) => {
      if (!resp.ok) throw new ApiError('http', 'HTTP ' + resp.status, resp.status);
      let body = null;
      try { body = await resp.json(); } catch { /* 允许空响应体 */ }
      return body;
    });
  } catch (e) {
    if (e instanceof ApiError) throw e;
    throw offline();
  }
}

/** 提交下载。返回 { status, body }，由 logic.mapDownloadResponse 统一判定。 */
export async function postDownload(base, secret, payload) {
  try {
    return await withTimeout(base + '/api/download', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-Kokona-Secret': secret || '',
      },
      body: JSON.stringify(payload),
    }, TIMEOUT_DOWNLOAD, async (resp) => {
      let body = null;
      try { body = await resp.json(); } catch { /* 允许空响应体 */ }
      return { status: resp.status, body };
    });
  } catch (e) {
    if (e instanceof ApiError) throw e;
    throw offline();
  }
}
