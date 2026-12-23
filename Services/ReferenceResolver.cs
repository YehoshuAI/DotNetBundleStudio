namespace DotNetBundleStudio;

// Discover installed reference packs without downloading or loading target code.
internal static class ReferenceResolver
{
    internal static string[] FindReferenceDirectories(string framework, IEnumerable<string> roots)
    {
        const string classic = ".NETFramework,Version=v";
        if (framework.StartsWith(classic, StringComparison.Ordinal))
        {
            if (!Version.TryParse(framework[classic.Length..], out var classicVersion) || classicVersion.Major != 4) return [];
            string folder = "v" + classicVersion;
            foreach (string root in roots.Distinct())
            {
                string candidate = Path.Combine(root, "Reference Assemblies", "Microsoft", "Framework", ".NETFramework", folder);
                if (File.Exists(Path.Combine(candidate, "mscorlib.dll"))) return ClassicDirectories(candidate);
                string package = Path.Combine(root, "microsoft.netframework.referenceassemblies.net" + classicVersion.ToString().Replace(".", ""));
                if (!Directory.Exists(package)) continue;
                foreach (var entry in Directory.EnumerateDirectories(package).Select(p => (Path: p, Version: Version.TryParse(Path.GetFileName(p), out var v) ? v : null)).Where(x => x.Version != null).OrderByDescending(x => x.Version).ThenBy(x => x.Path, StringComparer.Ordinal))
                {
                    candidate = Path.Combine(entry.Path, "build", ".NETFramework", folder);
                    if (File.Exists(Path.Combine(candidate, "mscorlib.dll"))) return ClassicDirectories(candidate);
                }
            }
            return [];
        }
        const string prefix = ".NETCoreApp,Version=v";
        const string standard = ".NETStandard,Version=v";
        bool isStandard = framework.StartsWith(standard, StringComparison.Ordinal);
        if (!isStandard && !framework.StartsWith(prefix, StringComparison.Ordinal)) return [];
        if (!Version.TryParse(framework[(isStandard ? standard.Length : prefix.Length)..], out var version)) return [];
        string tfm = (isStandard ? "netstandard" : version.Major < 5 ? "netcoreapp" : "net") + $"{version.Major}.{version.Minor}";
        string[] packs = isStandard ? ["NETStandard.Library.Ref"] : ["Microsoft.NETCore.App.Ref", "Microsoft.WindowsDesktop.App.Ref", "Microsoft.AspNetCore.App.Ref"];
        var result = new List<string>();
        foreach (string pack in packs)
        {
            var candidates = new List<(Version Version, string Path)>();
            foreach (string root in roots.Distinct())
            {
                string dir = Path.Combine(root, "packs", pack);
                if (!Directory.Exists(dir)) continue;
                foreach (string entry in Directory.EnumerateDirectories(dir))
                {
                    if (!Version.TryParse(Path.GetFileName(entry), out var v) || (!isStandard && (v.Major != version.Major || v.Minor != version.Minor)) || (isStandard && v.Major != version.Major)) continue;
                    string reference = Path.Combine(entry, "ref", tfm);
                    if (Directory.Exists(reference)) candidates.Add((v, reference));
                }
            }
            if (candidates.Count == 0 && pack == packs[0]) return [];
            if (candidates.Count > 0) result.Add(candidates.OrderByDescending(x => x.Version).ThenBy(x => x.Path, StringComparer.Ordinal).First().Path);
        }
        return result.ToArray();
    }

    private static string[] ClassicDirectories(string root)
    {
        string facades = Path.Combine(root, "Facades");
        return Directory.Exists(facades) ? [root, facades] : [root];
    }

    internal static IEnumerable<string> InstalledRoots()
    {
        var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        if (runtime.Parent?.Parent?.Parent is { } root) yield return root.FullName;
        if (OperatingSystem.IsWindows() && Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) is { Length: > 0 } programFiles) yield return programFiles;
        if (Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } cache && Path.IsPathFullyQualified(cache)) yield return cache;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0) yield return Path.Combine(home, ".nuget", "packages");
        foreach (string key in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_X86", "DOTNET_ROOT_ARM64" })
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } path && Path.IsPathFullyQualified(path)) yield return path;
    }
}
