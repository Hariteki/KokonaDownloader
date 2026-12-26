const hostInput = document.getElementById('host');
const portInput = document.getElementById('port');
const pasteBtn = document.getElementById('paste');
const secretState = document.getElementById('secretState');
const autoCaptureInput = document.getElementById('autoCapture');
const forceAttachmentInput = document.getElementById('forceAttachment');
const saveBtn = document.getElementById('save');
const hint = document.getElementById('hint');

// 加载完成前禁止保存：否则用户抢在异步 get-status 返回前点保存，会把 host/port/开关重置成默认值（EXT-M10）
saveBtn.disabled = true;

function setState(text, tone) {
  secretState.textContent = text;
  secretState.className = 'state' + (tone ? ' ' + tone : '');
}

function setHint(text, tone) {
  hint.textContent = text;
  hint.className = 'hint' + (tone ? ' ' + tone : '');
}

async function load() {
  const resp = await chrome.runtime.sendMessage({ type: 'get-status' });
  const s = (resp && resp.settings) || {};
  hostInput.value = s.host || '127.0.0.1';
  portInput.value = s.port || 16800;
  autoCaptureInput.checked = s.autoCapture !== false;
  forceAttachmentInput.checked = s.forceAttachment === true;

  // 密钥以"是否已配对"呈现：不回显明文；官方扩展会自动配对并保存专用令牌
  const st = resp && resp.status;
  if (s.secret && st && st.online && !st.keyValid) {
    setState('令牌失效，正在重试', 'err');
  } else if (s.secret && st && st.online && st.keyValid) {
    setState('已连接', 'ok');
  } else if (s.secret) {
    setState('客户端未运行', 'warn');
  } else if (st && st.online) {
    setState('未配对', 'err');
  } else {
    setState('等待客户端启动', '');
  }
  saveBtn.disabled = false;
}

saveBtn.addEventListener('click', async () => {
  saveBtn.disabled = true;
  setHint('', '');
  const patch = {
    host: hostInput.value.trim() || '127.0.0.1',
    port: parseInt(portInput.value, 10) || 16800,
    autoCapture: autoCaptureInput.checked,
    forceAttachment: forceAttachmentInput.checked,
  };
  const r = await chrome.runtime.sendMessage({ type: 'save-settings', patch });
  const ok = r && r.status && r.status.online && r.status.keyValid;
  setHint(ok ? '已保存，连接正常' : '已保存，未连接客户端', ok ? 'ok' : 'warn');
  saveBtn.disabled = false;
  await load().catch(() => { });
});

/**
 * 读剪贴板里的密钥。客户端复制的是一串 32 位十六进制，这里顺手去掉所有空白
 * （从聊天工具/文档里复制常带换行和空格）。读不到返回 null，与"空剪切板"区分开。
 */
async function readClipboardSecret() {
  try {
    const text = await navigator.clipboard.readText();
    return (text || '').replace(/\s+/g, '');
  } catch {
    return null;
  }
}

pasteBtn.addEventListener('click', async () => {
  pasteBtn.disabled = true;
  setHint('', '');
  setState('正在读取剪贴板…', '');
  const secret = await readClipboardSecret();

  if (secret === null) {
    setState('无法读取剪贴板', 'err');
    pasteBtn.disabled = false;
    return;
  }
  if (!secret) {
    setState('剪贴板为空', 'err');
    pasteBtn.disabled = false;
    return;
  }

  // 地址、端口与密钥一起提交：用户可能刚改了端口，单独存密钥会用旧地址去验证
  const conn = {
    host: hostInput.value.trim() || '127.0.0.1',
    port: parseInt(portInput.value, 10) || 16800,
    secret,
  };
  // 先验证再落盘：错的密钥不该被当成"已配对"
  const test = await chrome.runtime.sendMessage({ type: 'test-connection', settings: conn });
  if (test && test.ok) {
    await chrome.runtime.sendMessage({ type: 'save-settings', patch: conn });
    setHint('已保存，连接正常', 'ok');
  } else if (test && test.code === 'unauthorized') {
    setState('密钥无效', 'err');
    pasteBtn.disabled = false;
    return;
  } else if (test && test.code === 'offline') {
    // 客户端没运行时也保存：等它启动就自动连上
    await chrome.runtime.sendMessage({ type: 'save-settings', patch: conn });
    setHint('已保存，客户端未运行', 'warn');
  } else {
    setState('连接失败', 'err');
    pasteBtn.disabled = false;
    return;
  }

  await load().catch(() => { });
  pasteBtn.disabled = false;
});

load().catch(() => {
  setHint('读取设置失败', 'err');
  saveBtn.disabled = true;
});
