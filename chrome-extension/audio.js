const endpoint = 'ws://127.0.0.1:49372/livetranslate/';
let current;
const status = (badge, title) => chrome.runtime.sendMessage({target: 'worker', badge, title});

function stop(session) {
  if (session.closed) return;
  session.closed = true;
  clearInterval(session.meter);
  session.socket.close();
  session.stream?.getTracks().forEach(track => track.stop());
  session.playback?.close();
  session.encoder?.close();
  if (session !== current) return;
  current = null;
  status('', '选择当前标签页的音频');
}

async function capture({id, title, tabId}) {
  const socket = new WebSocket(endpoint);
  const session = {socket, tabId};
  try {
    await new Promise((resolve, reject) => {
      socket.onopen = resolve;
      socket.onerror = () => reject(Error('请先启动 LiveTranslate 客户端。'));
    });
    socket.onclose = () => stop(session);
    const stream = await navigator.mediaDevices.getUserMedia({
      audio: {mandatory: {chromeMediaSource: 'tab', chromeMediaSourceId: id}}, video: false
    });
    if (session.closed) {
      stream.getTracks().forEach(track => track.stop());
      throw Error('客户端连接已结束。');
    }
    session.stream = stream;
    stream.getAudioTracks()[0].onended = () => stop(session);

    // tabCapture suppresses the tab's normal output. Restore it at the native sample rate.
    const playback = session.playback = new AudioContext();
    const source = playback.createMediaStreamSource(stream);
    source.connect(playback.destination);
    await playback.resume();
    if (session.closed) throw Error("客户端连接已结束。");
    const encoder = session.encoder = new AudioContext({sampleRate: 16000});
    await encoder.audioWorklet.addModule('pcm.js');
    if (session.closed) throw Error('客户端连接已结束。');
    await encoder.resume();
    if (session.closed) throw Error("客户端连接已结束。");
    const node = new AudioWorkletNode(encoder, 'tab-pcm', {channelCount: 1, channelCountMode: 'explicit'});
    node.port.onmessage = ({data}) => {
      if (socket.readyState === WebSocket.OPEN && socket.bufferedAmount < 32000) socket.send(data);
    };
    node.onprocessorerror = () => stop(session);
    socket.onmessage = ({data}) => {
      if (current !== session || session.started) return;
      if (data === 'meter' && !session.meter) {
        const analyser = session.analyser = playback.createAnalyser();
        source.connect(analyser);
        const samples = new Float32Array(analyser.fftSize);
        session.meter = setInterval(() => {
          if (socket.readyState !== WebSocket.OPEN || socket.bufferedAmount) return;
          analyser.getFloatTimeDomainData(samples);
          let sum = 0;
          for (const sample of samples) sum += sample * sample;
          socket.send('level:' + Math.round(Math.sqrt(sum / samples.length) * 32768));
        }, 100);
        return;
      }
      if (data !== 'start') return;
      clearInterval(session.meter);
      if (session.analyser) source.disconnect(session.analyser);
      session.started = true;
      encoder.createMediaStreamSource(stream).connect(node).connect(encoder.destination);
      status('ON', '正在翻译，点击停止共享');
    };
    socket.send('ready:' + title);
    current = session;
    status('选', '已选中，请回到 LiveTranslate 开始翻译。点击可取消。');
  } catch (error) {
    stop(session);
    throw error;
  }
}

chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  if (msg.target !== 'audio') return;
  if (msg.type === 'stopIfActive') {
    const active = !!current && current.tabId === msg.tabId;
    if (active) stop(current);
    reply(active);
  } else if (msg.type === 'capture') {
    capture(msg).then(() => reply({ok: true}), error => reply({error: error.message}));
    return true;
  }
});
