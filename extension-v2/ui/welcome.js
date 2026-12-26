const stateEl = document.getElementById('pairState');
const textEl = document.getElementById('pairText');
const titleEl = document.getElementById('title');
let timer = 0;

async function refresh() {
  try {
    const resp = await chrome.runtime.sendMessage({ type: 'get-status' });
    const status = resp && resp.status;
    if (status && status.online && status.keyValid) {
      clearInterval(timer);
      titleEl.textContent = '海兔下载器已就绪';
      textEl.textContent = '已连接，可以开始下载了';
      stateEl.className = 'state ok';
    } else if (status && status.online) {
      titleEl.textContent = '请打开海兔下载器主程序';
      textEl.textContent = '正在连接…';
      stateEl.className = 'state';
    } else {
      titleEl.textContent = '请打开海兔下载器主程序';
      textEl.textContent = '正在等待主程序启动…';
      stateEl.className = 'state';
    }
  } catch {
    titleEl.textContent = '请打开海兔下载器主程序';
    textEl.textContent = '正在等待主程序启动…';
    stateEl.className = 'state';
  }
}

timer = setInterval(refresh, 2000);
refresh();
