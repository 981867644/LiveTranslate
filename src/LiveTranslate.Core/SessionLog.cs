using System.Text;

namespace LiveTranslate.Core;

/// <summary>
/// 仅记录连接生命周期与错误（不记录音频或 API Key），便于排查“为什么断开/重连”。
/// 文件位于 %APPDATA%\LiveTranslate\session.log，最多保留约 500 KB。
/// </summary>
public static class SessionLog
{
    private static readonly object Gate = new();

    public static string Path => System.IO.Path.Combine(SettingsStore.SettingsDirectory, "session.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var dir = SettingsStore.SettingsDirectory;
                Directory.CreateDirectory(dir);
                var file = Path;
                if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024)
                {
                    File.Delete(file);
                }
                var line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
                File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception)
        {
            // 日志失败不影响功能。
        }
    }
}
