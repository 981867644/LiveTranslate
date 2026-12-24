using System;
using System.Diagnostics;
using System.IO;
using System.Text;

// Built with the Windows .NET Framework compiler so the host needs no app runtime files.
internal static class Launcher
{
    private static void Main(string[] args)
    {
        if (args.Length == 0 || args[0] != "chrome-extension://hboliidldgnimdfffgefbkdelhjehdcj/") return;
        try
        {
            using (var input = new BinaryReader(Console.OpenStandardInput()))
            {
                int length = input.ReadInt32();
                const string request = "{\"action\":\"start\"}";
                if (length != request.Length || Encoding.UTF8.GetString(input.ReadBytes(length)) != request) return;
            }
            string path = File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.txt"));
            if (!Path.IsPathRooted(path) || !File.Exists(path) ||
                !String.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                Reply("missing");
                return;
            }
            using (Process.Start(new ProcessStartInfo(path) {
                WorkingDirectory = Path.GetDirectoryName(path), UseShellExecute = true
            })) { }
            Reply("started");
        }
        catch (Exception) { Reply("failed"); }
    }

    private static void Reply(string status)
    {
        byte[] bytes = Encoding.UTF8.GetBytes("\"" + status + "\"");
        using (var output = new BinaryWriter(Console.OpenStandardOutput()))
        {
            output.Write(bytes.Length);
            output.Write(bytes);
        }
    }
}
