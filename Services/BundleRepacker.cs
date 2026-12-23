using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Reflection.PortableExecutable;
using System.Text;

namespace DotNetBundleStudio;
internal static class BundleRepacker
{
    private const long Limit = 32L * 1024 * 1024 * 1024;
    internal static void CheckPath(string path)
    {
        for (string? p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse point: " + p);
    }
    private static void Copy(Stream input, Stream output, long length, CancellationToken token)
    {
        using var slice = new BundleExtractor.Slice(input, length); OperationIO.Copy(slice, output, token);
    }
    private static string HashEntry(Stream input, BundleAnalyzer.Entry e, CancellationToken token)
    {
        input.Position = e.offset;
        using var slice = new BundleExtractor.Slice(input, e.compressedSize == 0 ? e.size : e.compressedSize);
        using Stream decoded = e.compressedSize == 0 ? slice : new DeflateStream(slice, CompressionMode.Decompress, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024]; long total = 0; int n;
        while ((n = decoded.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); if (n > e.size - total) throw new InvalidDataException("Decoded size exceeds manifest."); total += n; hash.AppendData(buffer, 0, n); }
        if (total != e.size || slice.Remaining != 0) throw new InvalidDataException("Entry length mismatch.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    internal static string Build(string workspace, string source, string destination, string mode, bool reuse, bool fallback, bool allowChanges, IProgress<string> progress, string hostMode = "auto", string? templatePath = null, string? manualEntry = null, CancellationToken token = default, bool stripSignature = false)
    {
        token.ThrowIfCancellationRequested();
        if (hostMode is not ("auto" or "original" or "official" or "custom")) throw new InvalidDataException("Unknown host strategy.");
        if (mode is not ("original" or "none" or "fast" or "optimal" or "smallest")) throw new InvalidDataException("Unknown compression mode.");
        workspace = Path.GetFullPath(workspace); destination = Path.GetFullPath(destination);
        CheckPath(workspace); CheckPath(source); CheckPath(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("Choose a new output filename.");
        string metadata = Path.Combine(workspace, "workspace.json"); CheckPath(metadata);
        if (new FileInfo(metadata).Length > 64 * 1024 * 1024) throw new InvalidDataException("Workspace metadata too large.");
        using var json = JsonDocument.Parse(File.ReadAllBytes(metadata)); var root = json.RootElement;
        if (root.GetProperty("schema").GetInt32() != 1) throw new InvalidDataException("Unsupported workspace schema.");
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!string.Equals(Convert.ToHexString(OperationIO.Hash(input, token)), root.GetProperty("sourceHash").GetString(), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Original executable hash mismatch.");
        var meta = JsonSerializer.SerializeToElement(BundleAnalyzer.Analyze(input, out var entries, token));
        if (entries is null || entries.Count == 0) throw new InvalidDataException("Missing bundle entries.");
        var certificate = Authenticode.Inspect(input);
        if (certificate.Size != 0 && !stripSignature) throw new InvalidDataException("Explicit authorization to remove Authenticode is required.");
        // Metadata is a reference, never the authority for original offsets.
        var saved = root.GetProperty("manifest");
        foreach (string key in new[] { "version", "header", "marker", "id", "flags", "count", "entries" })
            if (!JsonElement.DeepEquals(saved.GetProperty(key), meta.GetProperty(key)))
                throw new InvalidDataException("Workspace manifest mismatch: " + key);
        var savedHashes = root.GetProperty("hashes");
        if (savedHashes.GetArrayLength() != entries.Count) throw new InvalidDataException("Workspace hash count mismatch.");
        var originalHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        long verifiedTotal = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested(); var e = entries[i]; var h = savedHashes[i];
            if (e.size > Limit - verifiedTotal) throw new InvalidDataException("Original data exceeds limit.");
            verifiedTotal += e.size;
            if (h.GetProperty("path").GetString() != e.path || h.GetProperty("size").GetInt64() != e.size)
                throw new InvalidDataException("Workspace hash metadata mismatch.");
            string actual = HashEntry(input, e, token);
            if (!string.Equals(actual, h.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Workspace original hash mismatch: " + e.path);
            originalHashes.Add(e.path, actual);
        }
        uint major = uint.Parse(meta.GetProperty("version").GetString()!.Split('.')[0]);
        long marker = meta.GetProperty("marker").GetInt64(), header = meta.GetProperty("header").GetInt64();
        long prefix = entries.Min(e => e.offset);
        string? hostEntry = AppHostInspector.FindEntry(input, entries, prefix);
        string candidate = meta.GetProperty("entry").GetString() ?? "Unknown";
        string? configEntry = candidate.EndsWith(" (candidate)", StringComparison.Ordinal) ? candidate[..^12] : null;
        progress.Report("AppHost entry evidence: " + (hostEntry ?? "unresolved") + "; configuration candidate: " + (configEntry ?? "unresolved"));
        byte[]? alternative = null; long outputMarker = marker;
        if (hostMode is "official" or "custom")
        {
            if (templatePath is null) throw new InvalidDataException("Select a local host template.");
            CheckPath(templatePath);
            string? chosen = string.IsNullOrWhiteSpace(manualEntry) ? hostEntry ?? configEntry : manualEntry;
            if (chosen is null || !entries.Any(e => e.type == 1 && e.path == chosen)) throw new InvalidDataException("Select an existing managed entry assembly.");
            (alternative, outputMarker) = AppHostTemplate.Prepare(input, prefix, templatePath, chosen);
            hostEntry = chosen;
            progress.Report("Template native code and compatibility checks passed: " + chosen);
        }
        else progress.Report("Preserving original AppHost.");
        if (prefix < marker + 32 || prefix > header) throw new InvalidDataException("Invalid AppHost boundary.");
        if (major < 6 && mode is not ("original" or "none")) throw new InvalidDataException("Compression requires bundle v6.");
        if (entries.Any(e => e.type > 5)) throw new InvalidDataException("Unknown entry type.");
        long previous = prefix;
        foreach (var e in entries.OrderBy(e => e.offset).ThenBy(e => e.size)) { if (e.offset < previous) throw new InvalidDataException("Overlapping entries."); previous = checked(e.offset + (e.compressedSize == 0 ? e.size : e.compressedSize)); }
        if (entries.Count(e => e.type == 3) > 1 || entries.Count(e => e.type == 4) > 1) throw new InvalidDataException("Ambiguous configuration entries.");
        // Reject trailing overlay rather than silently discard unknown data.
        input.Position = header; using var reader = new BinaryReader(input, Encoding.UTF8, true);
        reader.ReadUInt32(); reader.ReadUInt32(); reader.ReadInt32(); reader.ReadString(); ulong flags = 0;
        if (major >= 2) { for (int i = 0; i < 4; i++) reader.ReadInt64(); flags = reader.ReadUInt64(); }
        foreach (var e in entries) { reader.ReadInt64(); reader.ReadInt64(); if (major >= 6) reader.ReadInt64(); reader.ReadByte(); reader.ReadString(); }
        if (certificate.Size == 0) { if (input.Position != input.Length) throw new InvalidDataException("Unknown trailing overlay; reconstruction refused."); }
        else
        {
            if (certificate.Offset < input.Position || certificate.Offset - input.Position > 7 || certificate.Directory + 8 > prefix || certificate.Checksum + 4 > prefix) throw new InvalidDataException("Unsupported signed bundle layout.");
            while (input.Position < certificate.Offset) if (input.ReadByte() != 0) throw new InvalidDataException("Unknown data before certificate table.");
            progress.Report("Authenticode certificate table will be omitted from output; original preserved.");
        }
        string payload = Path.Combine(workspace, "files"); CheckPath(payload);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var paths = new List<string>();
        long originalTotal = 0;
        foreach (var e in entries)
        {
            if (e.size > Limit - originalTotal) throw new InvalidDataException("Original data exceeds limit."); originalTotal += e.size;
            var parts = e.path.Replace('\\', '/').Split('/');
            foreach (var part in parts) { string stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant(); if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':') || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]))) throw new InvalidDataException("Unsafe entry path."); }
            string path = Path.GetFullPath(Path.Combine(payload, Path.Combine(parts)));
            if (!path.StartsWith(payload + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !names.Add(path)) throw new InvalidDataException("Conflicting entry path.");
            if (File.Exists(path)) { CheckPath(path); paths.Add(path); }
            else if (!allowChanges || e.type is 3 or 4 || (e.type == 1 && (hostEntry is null && configEntry is null || string.Equals(e.path, hostEntry, StringComparison.OrdinalIgnoreCase) || string.Equals(e.path, configEntry, StringComparison.OrdinalIgnoreCase)))) throw new InvalidDataException("Required entry missing: " + e.path);
            else paths.Add(string.Empty);
        }
        var planned = new List<BundleAnalyzer.Entry>(); var plannedPaths = new List<string>();
        int removed = 0, added = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            if (paths[i].Length == 0) { removed++; progress.Report((entries[i].type is 1 or 2 ? "WARNING: dependency removed: " : "Removed: ") + entries[i].path); continue; }
            planned.Add(entries[i]); plannedPaths.Add(paths[i]);
        }
        var pending = new Stack<string>(); pending.Push(payload);
        int visited = 0;
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested(); string dir = pending.Pop(); CheckPath(dir);
            foreach (string item in Directory.EnumerateFileSystemEntries(dir))
            {
                if (++visited > 100000) throw new InvalidDataException("Workspace tree too large.");
                CheckPath(item);
                if (Directory.Exists(item)) { pending.Push(item); continue; }
                if (names.Contains(item)) continue;
                if (!allowChanges) throw new InvalidDataException("Unexpected workspace file: " + item);
                string relative = Path.GetRelativePath(payload, item).Replace('\\', '/');
                byte type = AppHostInspector.Classify(item);
                if (!names.Add(item)) throw new InvalidDataException("Conflicting new entry.");
                planned.Add(new(relative, type, 0, 0, 0)); plannedPaths.Add(item); added++; progress.Report("Added: " + relative);
            }
        }
        if (planned.Count > 50000) throw new InvalidDataException("Too many entries.");
        entries = planned; paths = plannedPaths;
        progress.Report($"Workspace validated: {added} added, {removed} removed.");
        token.ThrowIfCancellationRequested();
        if (alternative is null && AppHostTemplate.HasUnpatchedPath(input, prefix))
            throw new AppHostFallbackRequiredException("Original AppHost contains an unpatched application-path field.");
        string temp = Path.Combine(Path.GetDirectoryName(destination)!, ".bundle-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            var rebuilt = new List<BundleAnalyzer.Entry>(); var hashes = new List<string>(); long total = 0; int reused = 0, modified = 0, intact = 0;
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                created = true; input.Position = 0; if (alternative is null) Copy(input, output, prefix, token); else output.Write(alternative);
                if (certificate.Size != 0 && alternative is null)
                {
                    output.Position = certificate.Directory; output.Write(new byte[8]);
                    output.Position = certificate.Checksum; output.Write(new byte[4]);
                    output.Position = prefix;
                }
                for (int i = 0; i < entries.Count; i++)
                {
                    token.ThrowIfCancellationRequested(); var e = entries[i]; CheckPath(paths[i]); using var file = new FileStream(paths[i], FileMode.Open, FileAccess.Read, FileShare.Read);
                    long size = file.Length; if (size > Limit - total) throw new InvalidDataException("Workspace exceeds 32 GiB."); total += size;
                    string hash = Convert.ToHexString(OperationIO.Hash(file, token)); hashes.Add(hash); file.Position = 0;
                    if (originalHashes.TryGetValue(e.path, out var baseline)) { if (hash == baseline) intact++; else { modified++; progress.Report("Modified: " + e.path); } }
                    bool compress = major >= 6 && e.type is not (3 or 4) && (mode == "original" ? e.compressedSize > 0 : mode != "none");
                    bool compatible = mode == "original" || mode == "none" && e.compressedSize == 0;
                    bool unchanged = reuse && compatible && size == e.size && originalHashes.TryGetValue(e.path, out var originalHash) && hash == originalHash;
                    // Align raw assemblies to 16 bytes, as required by the Windows bundle writer.
                    while (output.Position % 16 != 0) output.WriteByte(0);
                    long offset = output.Position, compressed = 0;
                    if (unchanged) { input.Position = e.offset; Copy(input, output, e.compressedSize == 0 ? e.size : e.compressedSize, token); compressed = e.compressedSize; reused++; }
                    else if (compress && size > 0)
                    {
                        var level = mode switch { "fast" => CompressionLevel.Fastest, "smallest" => CompressionLevel.SmallestSize, _ => CompressionLevel.Optimal };
                        try { using (var deflate = new DeflateStream(output, level, true)) OperationIO.Copy(file, deflate, token); compressed = output.Position - offset; }
                        catch (Exception ex) when (fallback && ex is InvalidDataException) { compressed = size; }
                        if (compressed >= size) { output.SetLength(offset); output.Position = offset; file.Position = 0; OperationIO.Copy(file, output, token); compressed = 0; }
                    }
                    else OperationIO.Copy(file, output, token);
                    rebuilt.Add(new(e.path, e.type, offset, size, compressed));
                    if ((i+1)%25 == 0 || i+1 == entries.Count) progress.Report($"Repacked {i+1}/{entries.Count} entries; reused {reused}.");
                }
                long newHeader = output.Position;
                using (var writer = new BinaryWriter(output, new UTF8Encoding(false, true), true))
                {
                    writer.Write(major); writer.Write(0u); writer.Write(rebuilt.Count); writer.Write(Guid.NewGuid().ToString("N"));
                    if (major >= 2) { foreach (byte type in new byte[] {3,4}) { var e = rebuilt.SingleOrDefault(x => x.type == type); writer.Write(e?.offset ?? 0L); writer.Write(e?.size ?? 0L); } writer.Write(flags); }
                    foreach (var e in rebuilt) { writer.Write(e.offset); writer.Write(e.size); if (major >= 6) writer.Write(e.compressedSize); writer.Write(e.type); writer.Write(e.path); }
                    output.Position = outputMarker - 8; writer.Write(newHeader); writer.Flush();
                }
                output.Flush(true);
                output.Position = 0;
                using (var check = new PEReader(output, PEStreamOptions.LeaveOpen))
                {
                    var h = check.PEHeaders.PEHeader ?? throw new InvalidDataException("Invalid output PE.");
                    if (h.CertificateTableDirectory.Size != 0 || h.CertificateTableDirectory.RelativeVirtualAddress != 0) throw new InvalidDataException("Unexpected output certificate table.");
                }
                BundleAnalyzer.Analyze(output, out var verified, token);
                if (verified is null || !verified.SequenceEqual(rebuilt)) throw new InvalidDataException("Rebuilt manifest validation failed.");
                for (int i = 0; i < verified.Count; i++) if (HashEntry(output, verified[i], token) != hashes[i]) throw new InvalidDataException("Output hash mismatch: " + verified[i].path);
            }
            token.ThrowIfCancellationRequested(); File.Move(temp, destination, false); created = false;
            // Reporting is non-transactional: a listener failure after commit
            // must not turn an already committed output into a false failure.
            try
            {
                progress.Report($"Workspace changes: {intact} unchanged, {modified} modified, {added} added, {removed} removed.");
                progress.Report("Manifest and all payload SHA-256 hashes verified.");
            }
            catch (Exception ex) { Diagnostics.Write("Repack completion report: " + ex.Message); }
            return destination;
        }
        finally { if (created) File.Delete(temp); }
    }
}
