using LiveTranslate.Core.Protocol;

namespace LiveTranslate.Core.Realtime;

/// <summary>只解析所选服务的配置。重连沿用启动时的参数，不再读取可变的界面设置。</summary>
internal static class RealtimeClientFactory
{
    public static Func<IRealtimeClient> Prepare(AppSettings settings, Func<TrtcOptions, IRealtimeClient>? trtcFactory)
    {
        var source = settings.SourceLanguage;
        var target = settings.TargetLanguage;
        switch (settings.Provider)
        {
            case TranslationProvider.Doubao:
                var key = settings.DoubaoKey?.Trim() ?? "";
                if (DoubaoRealtimeClient.Validate(key, source, target) is { } error)
                    throw new ArgumentException(error);
                var doubao = DoubaoOptions.From(settings);
                return () => new DoubaoRealtimeClient(key, source, target, doubao);

            case TranslationProvider.Trtc:
                var trtc = TrtcOptions.From(settings);
                if (trtc.ValidationError is { } trtcError) throw new ArgumentException(trtcError);
                if (trtcFactory == null) throw new ArgumentException("未加载 TRTC 组件");
                return () => trtcFactory(trtc);

            case TranslationProvider.Tencent:
                var tencent = new TencentOptions(settings.TencentAppId, settings.TencentKey ?? "", source, target);
                if (tencent.ValidationError is { } tencentError) throw new ArgumentException(tencentError);
                return () => new TencentRealtimeClient(tencent);

            default:
                if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.BailianModel))
                    throw new ArgumentException("请先填写阿里云百炼 API Key 和模型名称。");
                if (!LanguageRules.Qwen38.Supports(source, target))
                    throw new ArgumentException("请重新选择当前服务支持的源语言和目标语言。");
                var bailian = new RealtimeClientOptions
                {
                    ApiKey = settings.ApiKey.Trim(),
                    WorkspaceId = settings.WorkspaceId,
                    BaseUrl = settings.BaseUrl,
                    BailianModel = settings.BailianModel,
                    Region = settings.Region,
                    Session = new RealtimeSessionOptions
                    {
                        TargetLanguage = target,
                        SourceLanguage = source == "auto" ? null : source,
                        TextOnly = true,
                        Hotwords = settings.ParseHotwords(),
                        SilenceDurationMs = settings.SilenceDurationMs,
                        VadThreshold = settings.VadThreshold
                    }
                };
                return () => new BailianRealtimeClient(bailian);
        }
    }
}
