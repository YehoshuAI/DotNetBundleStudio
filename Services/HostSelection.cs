using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
namespace DotNetBundleStudio;
internal static class HostSelection
{
    internal sealed record Candidate(string Path, string Label, bool Compatible) { public override string ToString() => Label; }
    internal sealed record Result(string[] Entries, string? Suggested, Candidate[] Templates, string Architecture, string Framework, string BundleVersion);
    internal static Result Discover(string workspace, string source, bool official)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var meta = JsonSerializer.SerializeToElement(BundleAnalyzer.Analyze(input, out var entries));
        if (entries is null || entries.Count == 0) throw new InvalidDataException("Invalid original bundle.");
        long prefix = entries.Min(e => e.offset);
        string? suggested = AppHostInspector.FindEntry(input, entries, prefix);
        string hint = meta.GetProperty("entry").GetString() ?? "";
        if (suggested is null && hint.EndsWith(" (candidate)")) suggested = hint[..^12];
        string payload = Path.GetFullPath(Path.Combine(workspace, "files"));
        var names = new List<string>();
        foreach (var e in entries.Where(e => e.type == 1))
        {
            string path = Path.GetFullPath(Path.Combine(payload, e.path));
            if (!path.StartsWith(payload + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) continue;
            try { BundleRepacker.CheckPath(path); using var stream = File.OpenRead(path); using var pe = new PEReader(stream); if (pe.HasMetadata && pe.PEHeaders.CorHeader is not null) names.Add(e.path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException) { }
        }
        if (names.Count == 0) throw new InvalidDataException("No existing managed assemblies from the original manifest were found in the workspace.");
        if (!names.Contains(suggested ?? "")) suggested = null;
        var candidates = new List<Candidate>();
        if (official)
        {
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? root in new[] { Environment.GetEnvironmentVariable("DOTNET_ROOT"), Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"), Environment.GetEnvironmentVariable("DOTNET_ROOT_X86"), Environment.GetEnvironmentVariable("DOTNET_ROOT_ARM64"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet") })
                if (!string.IsNullOrWhiteSpace(root)) roots.Add(Path.Combine(root, "packs"));
            string cache = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            roots.Add(cache);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string root in roots.Where(Directory.Exists))
            foreach (string pack in Directory.EnumerateDirectories(root, "*", opts).Where(p => Path.GetFileName(p).StartsWith("Microsoft.NETCore.App.Host.win-", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(p).StartsWith("Microsoft.NETCore.App.Runtime.win-", StringComparison.OrdinalIgnoreCase)))
            foreach (string version in Directory.EnumerateDirectories(pack, "*", opts))
            {
                string rid = Path.GetFileName(pack).Split('.').Last();
                foreach (string file in new[] { "apphost.exe", "singlefilehost.exe" })
                {
                    string path = Path.Combine(version, "runtimes", rid, "native", file);
                    if (!File.Exists(path) || !seen.Add(path)) continue;
                    if (candidates.Count >= 256) break;
                    candidates.Add(Check(input, prefix, path, suggested ?? names[0], $"{rid} | {Path.GetFileName(version)} | {file}"));
                }
            }
        }
        return new(names.OrderBy(n => n).ToArray(), suggested, candidates.OrderByDescending(c => c.Compatible).ThenBy(c => c.Label).ToArray(), meta.GetProperty("architecture").GetString() ?? "Unknown", meta.GetProperty("framework").GetString() ?? "Unknown", meta.GetProperty("version").GetString() ?? "Unknown");
    }
    internal static Candidate Check(FileStream input, long prefix, string path, string entry, string label)
    {
        try { BundleRepacker.CheckPath(path); AppHostTemplate.Prepare(input, prefix, path, entry); return new(path, label + " — Compatible", true); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException or ArgumentException or InvalidOperationException) { return new(path, label + " — " + ex.Message, false); }
    }
}
