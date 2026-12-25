using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Captions;

/// <summary>一条字幕：同一段语音的原文与译文，随增量事件实时更新。</summary>
public sealed class CaptionEntry
{
    public CaptionEntry(long sequence)
    {
        Sequence = sequence;
    }

    public long Sequence { get; }

    public string SourceItemId { get; set; } = string.Empty;

    public string? TranslationItemId { get; set; }

    public string? ResponseId { get; set; }

    /// <summary>已确认的原文（不含待确认文本）。</summary>
    public string SourceText { get; set; } = string.Empty;

    /// <summary>服务端尚未确认的推测文本，界面以弱化样式显示。</summary>
    public string SourcePending { get; set; } = string.Empty;

    public string TranslationText { get; set; } = string.Empty;

    public string TranslationPending { get; set; } = string.Empty;

    public string? Language { get; set; }

    public int? SpeakerId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public long? SourceFinalTick { get; private set; }
    public long? TranslationFinalTick { get; private set; }

    public bool SourceFinal
    {
        get => SourceFinalTick.HasValue;
        set => SourceFinalTick = value ? SourceFinalTick ?? Environment.TickCount64 : null;
    }

    public bool TranslationFinal
    {
        get => TranslationFinalTick.HasValue;
        set => TranslationFinalTick = value ? TranslationFinalTick ?? Environment.TickCount64 : null;
    }

    private CaptionLine? _snapshot;

    internal void Invalidate() => _snapshot = null;

    internal CaptionLine Snapshot(bool live)
    {
        if (_snapshot == null || _snapshot.IsLive != live)
        {
            _snapshot = new CaptionLine(Sequence, SourceText, SourcePending, TranslationText,
                TranslationPending, Language, SpeakerId, SourceFinal, TranslationFinal, live, CreatedAt)
            {
                SourceFinalTick = SourceFinalTick,
                TranslationFinalTick = TranslationFinalTick
            };
        }
        return _snapshot;
    }

    public bool IsSourceEmpty => SourceText.Length == 0 && SourcePending.Length == 0;
}

/// <summary>不可变的字幕后端快照条目，可安全跨线程传递给界面。</summary>
public sealed record CaptionLine(
    long Sequence,
    string SourceText,
    string SourcePending,
    string TranslationText,
    string TranslationPending,
    string? Language,
    int? SpeakerId,
    bool SourceFinal,
    bool TranslationFinal,
    bool IsLive,
    DateTime CreatedAt)
{
    public string FullSource => SourceText + SourcePending;
    public long? SourceFinalTick { get; init; }
    public long? TranslationFinalTick { get; init; }

    public bool IsSourceEmpty => SourceText.Length == 0 && SourcePending.Length == 0;
}

public sealed record CaptionSnapshot(IReadOnlyList<CaptionLine> Entries, bool HasLive)
{
    public long SessionStartSequence { get; init; }
}

/// <summary>
/// 把服务端零散的增量事件聚合为按语音段落排列的字幕列表。
/// </summary>
public sealed class CaptionStore
{
    private readonly object _gate = new();
    private readonly List<CaptionEntry> _entries = new();
    private readonly int _maxEntries;

    private CaptionEntry? _live;
    private long _nextSequence = 1;
    private long _sessionStartSequence = 1;

    public CaptionStore(int maxEntries = 500)
    {
        _maxEntries = Math.Max(10, maxEntries);
    }

    public event Action<CaptionSnapshot>? Changed;
    // 界面可延迟到下一次调度再读取快照，合并同一批原文和译文事件。
    internal event Action? Invalidated;

    public CaptionSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return BuildSnapshotLocked();
        }
    }

    private CaptionSnapshot BuildSnapshotLocked()
    {
        var lines = new CaptionLine[_entries.Count];
        for (var i = 0; i < lines.Length; i++)
        {
            var entry = _entries[i];
            lines[i] = entry.Snapshot(entry == _live);
        }
        return new CaptionSnapshot(Array.AsReadOnly(lines), _live != null) { SessionStartSequence = _sessionStartSequence };
    }

    // 保留主窗口历史，同时标记桌面字幕可以回看的起点。
    internal void BeginSession()
    {
        lock (_gate)
        {
            _sessionStartSequence = _nextSequence;
        }
        RaiseChanged();
    }

    public void Reset()
    {
        lock (_gate)
        {
            _entries.Clear();
            _live = null;
            _sessionStartSequence = _nextSequence = 1;
        }
        RaiseChanged();
    }

    public void Handle(RealtimeEvent evt)
    {
        var changed = false;

        lock (_gate)
        {
            switch (evt)
            {
                case SpeechStartedEvent started:
                    _live = CreateEntryLocked(started.ItemId, started.SpeakerId);
                    changed = true;
                    break;

                case TranscriptionDeltaEvent delta:
                    changed = ApplySourceDeltaLocked(delta);
                    break;

                case TranscriptionCompletedEvent completed:
                    changed = ApplySourceCompletedLocked(completed);
                    break;

                case TranscriptionFailedEvent failed:
                    changed = ApplySourceFailedLocked(failed);
                    break;

                case TranslationItemCreatedEvent created:
                    changed = ApplyTranslationItemCreatedLocked(created);
                    break;

                case TranslationDeltaEvent delta:
                    changed = ApplyTranslationDeltaLocked(delta);
                    break;

                case TranslationDoneEvent done:
                    changed = ApplyTranslationDoneLocked(done);
                    break;

                case ResponseCreatedEvent created:
                    changed = ApplyResponseCreatedLocked(created);
                    break;

                case ResponseDoneEvent done:
                    changed = ApplyResponseDoneLocked(done);
                    break;
            }
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    /// <summary>结束当前段落（例如停止翻译时），让最后一条字幕从"进行中"转为定稿。</summary>
    public void FinalizeLive()
    {
        var changed = false;
        lock (_gate)
        {
            if (_live != null)
            {
                _live.Invalidate();
                _live.SourceFinal = true;
                _live.SourcePending = string.Empty;
                _live.TranslationFinal = true;
                _live.TranslationPending = string.Empty;
                _live = null;
                changed = true;
            }
        }
        if (changed)
        {
            RaiseChanged();
        }
    }

    private CaptionEntry CreateEntryLocked(string? sourceItemId, int? speakerId)
    {
        var entry = new CaptionEntry(_nextSequence++)
        {
            SourceItemId = sourceItemId ?? string.Empty,
            SpeakerId = speakerId,
        };
        _entries.Add(entry);
        TrimLocked();
        return entry;
    }

    private bool ApplySourceDeltaLocked(TranscriptionDeltaEvent delta)
    {
        var entry = FindOrCreateSourceLocked(delta.ItemId);
        entry.Invalidate();

        entry.SourceText = DeltaAccumulator.Combine(entry.SourceText, delta.Append, delta.Cumulative);
        entry.SourcePending = delta.Pending;
        if (!string.IsNullOrEmpty(delta.Language))
        {
            entry.Language = delta.Language;
        }
        return true;
    }

    private bool ApplySourceCompletedLocked(TranscriptionCompletedEvent completed)
    {
        var entry = FindOrCreateSourceLocked(completed.ItemId);
        entry.Invalidate();

        entry.SourceText = completed.Transcript;
        entry.SourcePending = string.Empty;
        entry.SourceFinal = true;
        if (!string.IsNullOrEmpty(completed.Language))
        {
            entry.Language = completed.Language;
        }

        if (_live == entry && (entry.TranslationText.Length > 0 || entry.TranslationFinal))
        {
            _live = null;
        }
        return true;
    }

    private bool ApplySourceFailedLocked(TranscriptionFailedEvent failed)
    {
        var entry = FindOrCreateSourceLocked(failed.ItemId);
        entry.Invalidate();

        entry.SourceFinal = true;
        entry.SourcePending = string.Empty;
        return true;
    }

    private bool ApplyTranslationItemCreatedLocked(TranslationItemCreatedEvent created)
    {
        if (string.IsNullOrEmpty(created.ItemId))
        {
            return false;
        }

        var entry = ResolveTranslationEntryLocked(created.ItemId, created.PreviousItemId);
        if (entry.TranslationItemId == created.ItemId) return false;
        entry.TranslationItemId = created.ItemId;
        return true;
    }

    private bool ApplyTranslationDeltaLocked(TranslationDeltaEvent delta)
    {
        var entry = ResolveTranslationEntryLocked(delta.ItemId, null, delta.ResponseId);
        entry.Invalidate();

        entry.TranslationText = DeltaAccumulator.Combine(entry.TranslationText, delta.Append, delta.Cumulative);
        entry.TranslationPending = delta.Pending;
        if (!string.IsNullOrEmpty(delta.ResponseId))
        {
            entry.ResponseId = delta.ResponseId;
        }
        return true;
    }

    private bool ApplyTranslationDoneLocked(TranslationDoneEvent done)
    {
        var entry = ResolveTranslationEntryLocked(done.ItemId, null, done.ResponseId);
        entry.Invalidate();

        if (!string.IsNullOrEmpty(done.Transcript))
        {
            entry.TranslationText = done.Transcript;
        }
        entry.TranslationPending = string.Empty;
        entry.TranslationFinal = true;
        if (!string.IsNullOrEmpty(done.ResponseId))
        {
            entry.ResponseId = done.ResponseId;
        }

        if (_live == entry && entry.SourceFinal)
        {
            _live = null;
        }
        return true;
    }

    private bool ApplyResponseCreatedLocked(ResponseCreatedEvent created)
    {
        if (string.IsNullOrEmpty(created.ResponseId))
        {
            return false;
        }

        // 译文按语音段落顺序生成：登记到最早一条尚无译文响应的段落。
        foreach (var entry in _entries)
        {
            if (entry.Sequence < _sessionStartSequence) continue;
            if (string.IsNullOrEmpty(entry.ResponseId) && !entry.TranslationFinal)
            {
                entry.ResponseId = created.ResponseId;
                return true;
            }
        }

        return false;
    }

    private bool ApplyResponseDoneLocked(ResponseDoneEvent done)
    {
        CaptionEntry? target = null;

        if (!string.IsNullOrEmpty(done.ResponseId))
        {
            target = FindByResponseIdLocked(done.ResponseId);
        }

        if (target == null && !string.IsNullOrEmpty(done.Transcript))
        {
            target = ResolveTranslationEntryLocked(null, null, done.ResponseId);
        }

        if (target == null)
        {
            return false;
        }

        target.Invalidate();
        if (!string.IsNullOrEmpty(done.Transcript) && !target.TranslationFinal)
        {
            target.TranslationText = done.Transcript;
        }

        target.TranslationPending = string.Empty;
        target.TranslationFinal = true;

        if (_live == target && target.SourceFinal)
        {
            _live = null;
        }
        return true;
    }

    private CaptionEntry FindOrCreateSourceLocked(string? itemId)
    {
        if (!string.IsNullOrEmpty(itemId))
        {
            if (FindBySourceItemLocked(itemId) is { } existing) return existing;

            if (_live != null && string.IsNullOrEmpty(_live.SourceItemId))
            {
                _live.SourceItemId = itemId;
                return _live;
            }

            _live = CreateEntryLocked(itemId, null);
            return _live;
        }

        // 无 item_id 的增量：附加到当前正在进行的段落。
        if (_live == null || _live.SourceFinal)
        {
            _live = CreateEntryLocked(null, null);
        }
        return _live;
    }

    /// <summary>
    /// 定位译文所属字幕。优先按译文 item_id / response_id 精确匹配；
    /// 否则按 previous_item_id（对应原文项）匹配；再否则取最早的"尚未定稿"段落。
    /// </summary>
    private CaptionEntry ResolveTranslationEntryLocked(string? translationItemId, string? previousItemId, string? responseId = null)
    {
        if (!string.IsNullOrEmpty(translationItemId))
        {
            var byItem = FindByTranslationItemLocked(translationItemId);
            if (byItem != null)
            {
                return byItem;
            }
        }

        if (!string.IsNullOrEmpty(previousItemId))
        {
            var bySource = FindBySourceItemLocked(previousItemId);
            if (bySource != null)
            {
                return bySource;
            }
        }

        if (!string.IsNullOrEmpty(responseId))
        {
            var byResponse = FindByResponseIdLocked(responseId);
            if (byResponse != null)
            {
                return byResponse;
            }
        }

        // 按时间顺序取第一条尚未完成译文的段落；只有一个候选且其原文尚在流式输出时也可复用。
        foreach (var entry in _entries)
        {
            if (entry.Sequence < _sessionStartSequence) continue;
            if (!entry.TranslationFinal && entry.TranslationText.Length == 0 && entry.TranslationPending.Length == 0)
            {
                return entry;
            }
            if (!entry.TranslationFinal && !entry.SourceFinal)
            {
                return entry;
            }
        }

        // 没有待翻译段落（例如首条事件就是译文）：新建一条仅含译文的字幕。
        var created = CreateEntryLocked(null, null);
        created.SourceFinal = true;
        return created;
    }

    private CaptionEntry? FindByTranslationItemLocked(string itemId)
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            if (entry.Sequence < _sessionStartSequence) break;
            if (entry.TranslationItemId == itemId)
            {
                return entry;
            }
        }
        return null;
    }

    private CaptionEntry? FindBySourceItemLocked(string itemId)
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            if (entry.Sequence < _sessionStartSequence) break;
            if (entry.SourceItemId == itemId)
            {
                return entry;
            }
        }
        return null;
    }

    private CaptionEntry? FindByResponseIdLocked(string responseId)
    {
        if (string.IsNullOrEmpty(responseId))
        {
            return null;
        }
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            if (entry.Sequence < _sessionStartSequence) break;
            if (entry.ResponseId == responseId)
            {
                return entry;
            }
        }
        return null;
    }

    private void TrimLocked()
    {
        while (_entries.Count > _maxEntries)
        {
            var oldest = _entries[0];
            _entries.RemoveAt(0);
            if (ReferenceEquals(_live, oldest))
            {
                _live = null;
            }
        }
    }

    private void RaiseChanged()
    {
        Invalidated?.Invoke();
        Changed?.Invoke(GetSnapshot());
    }
}

/// <summary>
/// 增量拼接规则：
/// - 3.8 的 delta 直接追加；
/// - 累积前缀只追加新增部分。
/// </summary>
public static class DeltaAccumulator
{
    public static string Combine(string existing, string incoming, bool cumulative)
    {
        if (string.IsNullOrEmpty(incoming))
        {
            return existing;
        }

        if (string.IsNullOrEmpty(existing))
        {
            return incoming;
        }

        if (!cumulative)
        {
            return existing + incoming;
        }

        if (incoming.StartsWith(existing, StringComparison.Ordinal))
        {
            return incoming;
        }

        if (existing.StartsWith(incoming, StringComparison.Ordinal))
        {
            return existing;
        }

        return existing + incoming;
    }
}
