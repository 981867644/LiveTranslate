namespace LiveTranslate.Core.Audio;

/// <summary>按采集顺序缓存 PCM。写满时仅覆盖最旧的数据，读取不足一帧时补静音。</summary>
internal sealed class PcmBuffer(int capacity)
{
    private readonly byte[] _data = new byte[capacity];
    private int _head;
    private int _count;

    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (_data)
        {
            if (pcm.Length > _data.Length) pcm = pcm[^_data.Length..];
            var tail = (_head + _count) % _data.Length;
            var first = Math.Min(pcm.Length, _data.Length - tail);
            pcm[..first].CopyTo(_data.AsSpan(tail));
            pcm[first..].CopyTo(_data);

            _count += pcm.Length;
            if (_count > _data.Length)
            {
                _head = (tail + pcm.Length) % _data.Length;
                _count = _data.Length;
            }
        }
    }

    public void Read(Span<byte> destination)
    {
        lock (_data)
        {
            var length = Math.Min(destination.Length, _count);
            var first = Math.Min(length, _data.Length - _head);
            _data.AsSpan(_head, first).CopyTo(destination);
            _data.AsSpan(0, length - first).CopyTo(destination[first..]);
            destination[length..].Clear();
            _head = (_head + length) % _data.Length;
            _count -= length;
        }
    }

    public void Clear()
    {
        lock (_data) _head = _count = 0;
    }
}
