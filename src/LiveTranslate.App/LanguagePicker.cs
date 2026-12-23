using LiveTranslate.Core;
using LiveTranslate.Core.Protocol;
using ComboBox = System.Windows.Controls.ComboBox;

namespace LiveTranslate.App;

internal sealed class LanguagePicker
{
    private readonly ComboBox _source, _target;
    private LanguageRules _rules = LanguageRules.Qwen38;
    private bool _loading, _enabled = true;
    private string _lastTarget = "zh";

    public event Action? Changed;

    public LanguagePicker(ComboBox source, ComboBox target)
    {
        _source = source;
        _target = target;
        source.SelectionChanged += (_, _) =>
        {
            if (_loading || source.SelectedItem is not LanguageOption option) return;
            if (target.SelectedItem is LanguageOption current && current.Code != "zhen")
                _lastTarget = current.Code;
            _loading = true;
            UpdateTargets(option.Code, _lastTarget);
            _loading = false;
            Changed?.Invoke();
        };
        target.SelectionChanged += (_, _) =>
        {
            if (!_loading && target.SelectedItem is LanguageOption) Changed?.Invoke();
        };
    }

    public void Load(AppSettings settings)
    {
        _rules = LanguageRules.For(settings);
        _rules.Normalize(settings);
        _loading = true;
        _source.ItemsSource = _rules.Sources;
        _source.SelectedItem = _rules.Sources.First(l => l.Code == settings.SourceLanguage);
        _source.ToolTip = _rules == LanguageRules.Qwen38 ? "手动选择向 Qwen 3.8 发送实验性语言提示，实际识别以服务端为准" :
            _rules == LanguageRules.Doubao ? "自动识别适用于中英混合，其他语种请手动选择" : "源语言（接收音频）";
        _lastTarget = settings.TargetLanguage == "zhen" ? "zh" : settings.TargetLanguage;
        UpdateTargets(settings.SourceLanguage, settings.TargetLanguage);
        _loading = false;
    }

    private void UpdateTargets(string source, string target)
    {
        var options = _rules.Targets(source);
        _target.ItemsSource = options;
        _target.SelectedItem = options.FirstOrDefault(l => l.Code == target) ?? options[0];
        SetEnabled(_enabled);
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        _source.IsEnabled = enabled && _source.Items.Count > 1;
        _target.IsEnabled = enabled && _target.Items.Count > 1;
    }

    public void Read(AppSettings settings)
    {
        settings.SourceLanguage = ((LanguageOption)_source.SelectedItem).Code;
        settings.TargetLanguage = ((LanguageOption)_target.SelectedItem).Code;
    }
}
