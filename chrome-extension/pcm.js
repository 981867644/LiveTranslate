class TabPCM extends AudioWorkletProcessor {
  packet = new Int16Array(640);
  index = 0;
  process(inputs) {
    const samples = inputs[0][0];
    if (samples) for (const value of samples) {
      this.packet[this.index++] = Math.max(-1, Math.min(1, value)) * 32767;
      if (this.index === this.packet.length) {
        this.port.postMessage(this.packet.buffer);
        this.index = 0;
      }
    }
    return true;
  }
}
registerProcessor('tab-pcm', TabPCM);
