// The desktop capture pipeline supplies signed 16-bit, mono, 16 kHz PCM.
const send = message => chrome.webview.postMessage(message);
let rtc, context, sink, nextTime = 0;
const fail = e => send({type:'error', message:e.message || String(e)});
window.addEventListener('error', e => fail(e));
async function join(params) {
    context = new AudioContext();
    await context.resume();
    sink = context.createMediaStreamDestination();
    rtc = TRTC.create({plugins:[RealtimeTranscriber]});
    rtc.on(TRTC.EVENT.ERROR, fail);
    rtc.on(TRTC.EVENT.REALTIME_TRANSCRIBER_MESSAGE, event => {
        for (const item of [event].flat()) {
            if (item.speakerUserId && item.speakerUserId !== params.userId) continue;
            send({type:'caption', id:String(item.segmentId), source:item.sourceText || '',
                target:item.translationTexts?.find(t=>t.language===params.target)?.text || '',
                done:!!item.isCompleted});
        }
    });
    const {target, ...room} = params;
    await rtc.enterRoom({...room, autoReceiveAudio:false, autoReceiveVideo:false});
    await rtc.startLocalAudio({option:{audioTrack:sink.stream.getAudioTracks()[0],
        echoCancellation:false, noiseSuppression:false, autoGainControl:false}});
    send({type:'joined'});
}
function play(data) {
    const bytes = atob(data);
    const buffer = context.createBuffer(1, bytes.length / 2, 16000);
    const samples = buffer.getChannelData(0);
    for (let i=0;i<samples.length;i++) {
        const n = bytes.charCodeAt(2*i) | (bytes.charCodeAt(2*i+1)<<8);
        samples[i] = (n<<16>>16)/32768;
    }
    const node = context.createBufferSource();
    node.buffer = buffer;
    node.connect(sink);
    nextTime = Math.max(nextTime, context.currentTime + .015);
    node.start(nextTime);
    nextTime += buffer.duration;
}
chrome.webview.addEventListener('message', async ({data})=>{
    try {
        if (typeof data === 'string') play(data);
        else if (data.type==='join') await join(data.room);
        else if (data.type==='exit') {
            await rtc?.exitRoom();
            rtc?.destroy();
            await context?.close();
            send({type:'exited'});
        }
    } catch(e) { fail(e); }
});
if (typeof TRTC === 'undefined' || typeof RealtimeTranscriber === 'undefined') fail(Error('腾讯 SDK 加载失败'));
else send({type:'loaded'});
