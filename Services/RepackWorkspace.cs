using System.Text.Json;

namespace DotNetBundleStudio;

// Selection convenience only: BundleRepacker still verifies the source hash,
// original manifest, entry hashes and all output validation before committing.
internal sealed record RepackWorkspace(string Root, string RecordedSource, string SourceHash)
{
    internal static RepackWorkspace Read(string workspace)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var metadata = Path.Combine(root, "workspace.json");
        var files = Path.Combine(root, "files");
        if (!File.Exists(metadata) || !Directory.Exists(files))
            throw new InvalidDataException("Select the Bundle-* workspace folder.");
        BundleRepacker.CheckPath(root);
        BundleRepacker.CheckPath(metadata);
        BundleRepacker.CheckPath(files);
        using var stream = new FileStream(metadata, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 64 * 1024 * 1024) throw new InvalidDataException("Workspace metadata too large.");
        using var doc = JsonDocument.Parse(stream);
        if (doc.RootElement.GetProperty("schema").GetInt32() != 1)
            throw new InvalidDataException("Unsupported workspace schema.");
        var source = doc.RootElement.GetProperty("source").GetString();
        var hash = doc.RootElement.GetProperty("sourceHash").GetString();
        if (string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source) ||
            string.IsNullOrEmpty(Path.GetFileName(source)) || hash is null || hash.Length != 64 ||
            !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid workspace source metadata.");
        return new(root, Path.GetFullPath(source), hash);
    }

    internal string? ResolveSource(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (File.Exists(RecordedSource))
        {
            BundleRepacker.CheckPath(RecordedSource);
            // Avoid a duplicate full-file hash in the ordinary path. Build verifies it.
            return RecordedSource;
        }

        // If the workspace and its original were moved together, consider only
        // the exact recorded filename next to the workspace, and verify its hash.
        var parent = Path.GetDirectoryName(Root);
        if (parent is null) return null;
        var nearby = Path.Combine(parent, Path.GetFileName(RecordedSource));
        if (!File.Exists(nearby)) return null;
        BundleRepacker.CheckPath(nearby);
        using var input = new FileStream(nearby, FileMode.Open, FileAccess.Read, FileShare.Read);
        return string.Equals(Convert.ToHexString(OperationIO.Hash(input, token)), SourceHash,
            StringComparison.OrdinalIgnoreCase) ? nearby : null;
    }

    internal string NextOutput(string source)
    {
        var parent = Path.GetDirectoryName(Root) ??
            throw new InvalidDataException("Workspace must have a parent folder.");
        BundleRepacker.CheckPath(parent);
        var stem = Path.GetFileNameWithoutExtension(source);
        for (int i = 1; i <= 10000; i++)
        {
            var candidate = Path.Combine(parent, stem + "-repacked" +
                (i == 1 ? "" : "-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)) + ".exe");
            // Existing files, directories and links are not candidates. Build
            // also commits with File.Move(overwrite:false), covering races.
            try { _ = File.GetAttributes(candidate); }
            catch (FileNotFoundException) { return candidate; }
            catch (DirectoryNotFoundException) { throw new IOException("Workspace parent folder is unavailable."); }
        }
        throw new IOException("No available automatic repack filename.");
    }
}
