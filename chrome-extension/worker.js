const page = 'offscreen.html';
let busy = false;

// Optional acknowledgement while the desktop installation guide is open.
chrome.runtime.onInstalled.addListener(() => {
  const socket = new WebSocket('ws://127.0.0.1:49372/livetranslate-install/');
  socket.onopen = () => socket.close();
});

async function status(text, title) {
  await chrome.action.setTitle({title});
  await chrome.action.setBadgeBackgroundColor({color: text === '!' ? '#b91c1c' : '#166752'});
  await chrome.action.setBadgeText({text});
}

chrome.runtime.onMessage.addListener(msg => {
  if (msg.target === 'worker') status(msg.badge, msg.title);
});

function probe() {
  return new Promise(resolve => {
    const socket = new WebSocket('ws://127.0.0.1:49372/livetranslate/');
    const finish = ok => {
      clearTimeout(timer);
      socket.onopen = socket.onerror = socket.onclose = null;
      socket.close();
      resolve(ok);
    };
    const timer = setTimeout(() => finish(false), 1200);
    socket.onopen = () => finish(true);
    socket.onerror = socket.onclose = () => finish(false);
  });
}

async function ensureClient() {
  if (await probe()) return;
  await status('…', '正在启动 LiveTranslate');
  let result;
  try {
    result = await chrome.runtime.sendNativeMessage('com.livetranslate.launcher', {action: 'start'});
  } catch (error) {
    throw Error('无法唤起软件：' + error.message);
  }
  if (result !== 'started')
    throw Error('无法启动 LiveTranslate，请从当前位置手动运行一次以修复路径。');
  const deadline = Date.now() + 20000;
  do {
    await new Promise(resolve => setTimeout(resolve, 300));
    if (await probe()) return;
  } while (Date.now() < deadline);
  throw Error('启动超时，请检查 LiveTranslate 是否正常运行后重试。');
}

chrome.action.onClicked.addListener(async tab => {
  if (busy) return;
  busy = true;
  try {
    const contexts = await chrome.runtime.getContexts({
      contextTypes: ['OFFSCREEN_DOCUMENT'], documentUrls: [chrome.runtime.getURL(page)]
    });
    if (!contexts.length) {
      await chrome.offscreen.createDocument({
        url: page, reasons: ['USER_MEDIA'],
        justification: '接收用户选中的标签页音轨，保持本地播放并向 LiveTranslate 发送音频'
      });
    } else if (await chrome.runtime.sendMessage({target: 'audio', type: 'stopIfActive', tabId: tab.id})) {
      return;
    }
    if (!tab.id || /^(chrome|chrome-extension|devtools):/.test(tab.url || ''))
      throw Error('请在需要翻译的普通网页上点击扩展。');

    await ensureClient();
    const id = await chrome.tabCapture.getMediaStreamId({targetTabId: tab.id});
    const result = await chrome.runtime.sendMessage({
      target: 'audio', type: 'capture', tabId: tab.id, id, title: (tab.title || 'Chrome 标签页').slice(0, 160)
    });
    if (!result?.ok) throw Error(result?.error || '未能连接采集页面。');
  } catch (error) {
    await status('!', error.message);
  } finally {
    busy = false;
  }
});
