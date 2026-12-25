using LiveTranslate.Core.Captions;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Tests;

public class CaptionTests
{
    [Fact]
    public void SnapshotSharesOnlyUnchangedLinesAndKeepsPriorValues()
    {
        var store = new CaptionStore();
        store.Handle(new SpeechStartedEvent("one", null, 1));
        var live = store.GetSnapshot();
        store.Handle(new SpeechStartedEvent("two", null, 2));
        var before = store.GetSnapshot();
        store.Handle(new TranscriptionDeltaEvent("two", "A", "B", "en", null, false));
        var after = store.GetSnapshot();
        Assert.True(live.Entries[0].IsLive);
        Assert.False(before.Entries[0].IsLive);
        Assert.Same(before.Entries[0], after.Entries[0]);
        Assert.Empty(before.Entries[1].FullSource);
        Assert.Equal("AB", after.Entries[1].FullSource);
        store.FinalizeLive();
        var final = store.GetSnapshot();
        Assert.False(final.HasLive);
        Assert.Equal("A", final.Entries[1].FullSource);
        Assert.NotNull(final.Entries[1].SourceFinalTick);
    }

    [Fact]
    public void LateTranslationUpdatesCorrectLineAfterAnotherSentenceStarts()
    {
        var store = new CaptionStore();
        store.Handle(new TranscriptionCompletedEvent("a", "hello", "en"));
        store.Handle(new TranslationItemCreatedEvent("ta", "a"));
        store.Handle(new TranscriptionCompletedEvent("b", "bye", "en"));
        store.Handle(new TranslationItemCreatedEvent("tb", "b"));
        store.Handle(new TranslationDeltaEvent("r", "ta", "你", "好", false));
        var snapshot = store.GetSnapshot();
        store.Handle(new ResponseDoneEvent("r", "completed", "你好", null, null));
        store.Handle(new TranslationDoneEvent("", "tb", "再见"));
        var entries = store.GetSnapshot().Entries;
        Assert.Equal("好", snapshot.Entries[0].TranslationPending);
        Assert.True(entries[0].TranslationFinal);
        Assert.Equal("你好", entries[0].TranslationText);
        Assert.Equal("再见", entries[1].TranslationText);
    }

    [Fact]
    public void ReusedIdsDoNotModifyPreviousSession()
    {
        var store = new CaptionStore();
        store.Handle(new TranscriptionCompletedEvent("1", "old", "en"));
        store.BeginSession();
        store.Handle(new TranscriptionCompletedEvent("1", "new", "en"));
        store.Handle(new TranslationItemCreatedEvent("1", "1"));
        store.Handle(new TranslationDoneEvent("1", "1", "新"));
        var snapshot = store.GetSnapshot();
        Assert.Equal(2, snapshot.SessionStartSequence);
        Assert.Equal("old", snapshot.Entries[0].SourceText);
        Assert.Empty(snapshot.Entries[0].TranslationText);
        Assert.Equal("新", snapshot.Entries[1].TranslationText);
    }

    [Fact]
    public void TrimmingAndResetKeepSnapshotsConsistent()
    {
        var store = new CaptionStore(10);
        CaptionSnapshot? latest = null;
        store.Changed += snapshot => latest = snapshot;
        for (var i = 0; i < 50; i++) store.Handle(new SpeechStartedEvent(i.ToString(), null, null));
        Assert.Equal(41, latest!.Entries[0].Sequence);
        Assert.Equal(50, latest.Entries[^1].Sequence);
        store.Reset();
        Assert.Empty(latest.Entries);
        Assert.False(latest.HasLive);
    }
}
