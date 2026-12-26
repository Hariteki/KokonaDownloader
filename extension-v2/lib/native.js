/**
 * 与桌面客户端的本机消息宿主（Native Messaging）通信：自动配对专用。
 * 宿主由客户端启动时注册（HKCU 注册表 + 宿主清单），只在扩展 SW / 扩展页面可用。
 * 永不抛异常：失败都以 { ok:false, code } 返回，调用方据此降级到手动粘贴。
 */

export const NATIVE_HOST = 'com.kokona.downloader';
const TIMEOUT_NATIVE = 5000;

export function hasNativeMessaging() {
  return typeof chrome !== 'undefined' && !!chrome.runtime &&
    typeof chrome.runtime.sendNativeMessage === 'function';
}

/** 向宿主要一次配对配置。返回 { ok:true, response } 或 { ok:false, code }。 */
export function requestNativeConfig() {
  return new Promise((resolve) => {
    if (!hasNativeMessaging()) { resolve({ ok: false, code: 'no-api' }); return; }
    let settled = false;
    const timer = setTimeout(() => {
      if (settled) return;
      settled = true;
      resolve({ ok: false, code: 'timeout' });
    }, TIMEOUT_NATIVE);
    const finish = (value) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      resolve(value);
    };
    try {
      chrome.runtime.sendNativeMessage(NATIVE_HOST, { type: 'get-config', v: 1 }, (resp) => {
        const err = chrome.runtime.lastError;
        if (err) {
          finish({ ok: false, code: 'host-missing', message: String(err.message || err) });
          return;
        }
        if (!resp || resp.ok !== true) {
          finish({ ok: false, code: (resp && resp.code) || 'failed' });
          return;
        }
        finish({ ok: true, response: resp });
      });
    } catch (e) {
      finish({ ok: false, code: 'host-missing', message: String(e && e.message ? e.message : e) });
    }
  });
}
