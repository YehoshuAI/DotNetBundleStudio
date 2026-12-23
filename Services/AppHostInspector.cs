using System.Text;
using System.Reflection.PortableExecutable;
namespace DotNetBundleStudio;
internal static class AppHostInspector
{
    // A matching NUL-terminated path in the native host is corroborating evidence,
    // not proof of the location of the SDK's patched application-path field.
    internal static string? FindEntry(FileStream input, IReadOnlyList<BundleAnalyzer.Entry> entries, long prefix)
    {
        if (prefix <= 0 || prefix > 64 * 1024 * 1024) return null;
        // A positively identified unpatched field overrides incidental assembly-name matches.
        if (AppHostTemplate.HasUnpatchedPath(input, prefix)) return null;
        input.Position = 0; byte[] host = new byte[(int)prefix]; input.ReadExactly(host);
        var matches = new List<string>();
        foreach (var e in entries.Where(e => e.type == 1 && e.path.Length <= 1024))
        {
            byte[] name = Encoding.UTF8.GetBytes(e.path + "\0");
            int index = host.AsSpan().IndexOf(name);
            if (index >= 0 && (index == 0 || host[index - 1] == 0)) matches.Add(e.path);
        }
        return matches.Count == 1 ? matches[0] : null;
    }
    internal static byte Classify(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (path.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Adding runtime configuration entries is not supported: " + path);
        if (ext == ".pdb") return 5;
        if (ext is not (".dll" or ".exe")) return 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pe = new PEReader(stream);
        if (pe.PEHeaders.PEHeader is null) throw new InvalidDataException("Invalid PE entry: " + path);
        return pe.HasMetadata && pe.PEHeaders.CorHeader != null ? (byte)1 : (byte)2;
    }
}
