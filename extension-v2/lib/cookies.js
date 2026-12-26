/**
 * 会话采集：Cookie / User-Agent / Accept-Language。
 * 站点访问权限已在 manifest 的 host_permissions 里声明，安装后默认可用。
 */

async function readCookieHeader(url) {
  try {
    const list = await chrome.cookies.getAll({ url });
    if (!Array.isArray(list) || list.length === 0) return '';
    return list.map((c) => `${c.name}=${c.value}`).join('; ');
  } catch {
    return ''; // 该 URL 不可读或权限被用户手动收回：降级为空
  }
}

/**
 * 采集一次请求需要的会话信息。
 * @param {string} url 目标下载地址
 * @param {{withCookies?: boolean}} [options] withCookies=false 时只取 UA/语言，不读取站点 Cookie
 * @returns {Promise<{cookie: string, userAgent: string, acceptLanguage: string}>}
 */
export async function collectSession(url, options = {}) {
  const nav = (typeof globalThis !== 'undefined' && globalThis.navigator) || {};
  const session = {
    cookie: '',
    userAgent: nav.userAgent || '',
    acceptLanguage: nav.language || '',
  };
  if (options.withCookies !== false && url && /^https?:/i.test(url)) {
    session.cookie = await readCookieHeader(url);
  }
  return session;
}
