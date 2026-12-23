using System.ComponentModel;
using System.Runtime.CompilerServices;
using LiveTranslate.Core.Captions;

namespace LiveTranslate.App;

public sealed class CaptionItemViewModel : INotifyPropertyChanged
{
    private string _sourceText = string.Empty;
    private string _sourcePending = string.Empty;
    private string _translationText = string.Empty;
    private string _translationPending = string.Empty;
    private bool _isLive;
    private bool _translationFinal;
    private string _meta = string.Empty;

    public CaptionItemViewModel(CaptionLine line)
    {
        Sequence = line.Sequence;
        Update(line);
    }

    public long Sequence { get; }

    public string SourceText { get => _sourceText; private set => Set(ref _sourceText, value); }

    public string SourcePending { get => _sourcePending; private set => Set(ref _sourcePending, value); }

    public string TranslationText { get => _translationText; private set => Set(ref _translationText, value); }

    public string TranslationPending { get => _translationPending; private set => Set(ref _translationPending, value); }

    public bool IsLive { get => _isLive; private set => Set(ref _isLive, value); }

    public bool TranslationFinal { get => _translationFinal; private set => Set(ref _translationFinal, value); }

    public string Meta { get => _meta; private set => Set(ref _meta, value); }

    public void Update(CaptionLine line)
    {
        SourceText = line.SourceText;
        SourcePending = line.SourcePending;
        TranslationText = line.TranslationText;
        TranslationPending = line.TranslationPending;
        IsLive = line.IsLive;
        TranslationFinal = line.TranslationFinal;

        var speaker = line.SpeakerId is { } id ? $"说话人 {id} · " : string.Empty;
        Meta = speaker + line.CreatedAt.ToString("HH:mm:ss");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
