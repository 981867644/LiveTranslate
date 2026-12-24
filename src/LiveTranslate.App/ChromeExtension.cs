using System.IO;
using System.Net;
using LiveTranslate.Core.Audio;

namespace LiveTranslate.App;

internal static class ChromeExtension
{
    internal static async Task<bool> WaitForInstallAsync(CancellationToken cancellation)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:49372/livetranslate-install/");
        try
        {
            listener.Start();
            while (true)
            {
                var context = await listener.GetContextAsync().WaitAsync(cancellation);
                if (context.Request.IsWebSocketRequest && context.Request.IsLocal &&
                    context.Request.Headers["Origin"] == ChromeTabSource.ExtensionOrigin)
                {
                    using var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                    return true;
                }
                context.Response.StatusCode = 403;
                context.Response.Close();
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (HttpListenerException) { return false; } // Installation still works without acknowledgement.
    }

    private const string HostName = "com.livetranslate.launcher";
    private const string HostKey = @"Software\Google\Chrome\NativeMessagingHosts\" + HostName;
    private static readonly string HostDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiveTranslate", "ChromeHost");

    internal static void RepairHost()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(HostKey);
        if (key == null) return;
        var target = Path.Combine(HostDirectory, "app.txt");
        if (!File.Exists(target) || File.ReadAllText(target) != Environment.ProcessPath ||
            !File.Exists(Path.Combine(HostDirectory, "Launcher.exe")) ||
            !File.Exists(Path.Combine(HostDirectory, "manifest.json")))
            RegisterHost();
    }

    private static void RegisterHost()
    {
        var executable = Environment.ProcessPath ?? throw new IOException("无法获取主程序路径。");
        Directory.CreateDirectory(HostDirectory);
        var launcher = Path.Combine(HostDirectory, "Launcher.exe");
        var manifest = Path.Combine(HostDirectory, "manifest.json");
        using var source = typeof(ChromeExtension).Assembly.GetManifestResourceStream("ChromeLauncher.exe")
            ?? throw new InvalidDataException("缺少 Chrome 启动器。");
        using (var output = File.Create(launcher + ".tmp")) source.CopyTo(output);
        File.Move(launcher + ".tmp", launcher, true);
        File.WriteAllText(Path.Combine(HostDirectory, "app.txt"), executable);
        File.WriteAllText(manifest, System.Text.Json.JsonSerializer.Serialize(new
        {
            name = HostName, description = "Start LiveTranslate", path = launcher,
            type = "stdio", allowed_origins = new[] { ChromeTabSource.ExtensionOrigin + "/" }
        }));
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(HostKey);
        key.SetValue("", manifest);
    }

    internal static string Install()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LiveTranslate", "ChromeExtension");
        Directory.CreateDirectory(directory);
        var assembly = typeof(ChromeExtension).Assembly;
        foreach (var name in new[] { "worker.js", "audio.js", "offscreen.html", "pcm.js",
                     "icon.png", "icon48.png", "icon128.png", "manifest.json" })
        {
            using var source = assembly.GetManifestResourceStream("ChromeExtension." + name)
                ?? throw new InvalidDataException($"缺少扩展文件 {name}");
            var target = Path.Combine(directory, name);
            var temp = target + ".tmp";
            using (var file = File.Create(temp)) source.CopyTo(file);
            File.Move(temp, target, overwrite: true);
        }
        RegisterHost();
        return directory;
    }
}
