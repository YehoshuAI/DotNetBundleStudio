namespace DotNetBundleStudio;

internal static class Diagnostics
{
    private static readonly object Gate = new();
    internal static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DotNetBundleStudio");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "crash.log");
                if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
                    File.Move(path, path + ".old", true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} [PID {Environment.ProcessId}] {message}{Environment.NewLine}");
            }
        }
        catch { /* Diagnostics must not cause a secondary failure. */ }
    }
}
