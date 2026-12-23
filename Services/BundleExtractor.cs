using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace DotNetBundleStudio;

internal static class BundleExtractor
{
    internal static string Extract(string source, string parent, IProgress<string> progress, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        source = Path.GetFullPath(source);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var manifest = BundleAnalyzer.Analyze(input, out var entries, token);
        if (entries is null) throw new InvalidDataException("Unsupported or missing bundle.");
        const long limit = 32L * 1024 * 1024 * 1024;
        long total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>();
        foreach (var e in entries)
        {
            token.ThrowIfCancellationRequested();
            if (e.size > limit - total) throw new InvalidDataException("Extraction exceeds 32 GiB safety limit.");
            total += e.size;
            var parts = e.path.Replace('\\', '/').Split('/');
            foreach (var part in parts)
            {
                var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
                if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':') || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3])))
                    throw new InvalidDataException("Unsafe manifest path: " + e.path);
            }
            var relative = string.Join(Path.DirectorySeparatorChar, parts);
            if (!names.Add(relative) || directories.Contains(relative)) throw new InvalidDataException("Conflicting manifest path: " + e.path);
            for (int i = 1; i < parts.Length; i++)
            {
                var dir = string.Join(Path.DirectorySeparatorChar, parts.Take(i));
                if (names.Contains(dir)) throw new InvalidDataException("File/directory collision: " + e.path);
                directories.Add(dir);
            }
            paths.Add(relative);
        }
        parent = Path.GetFullPath(parent);
        for (DirectoryInfo? d = new(parent); d != null; d = d.Parent)
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Destination contains a reparse point.");
        token.ThrowIfCancellationRequested();
        var root = Path.Combine(parent, "Bundle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var payload = Directory.CreateDirectory(Path.Combine(root, "files")).FullName;
        var hashes = new List<object>();
        var buffer = new byte[128 * 1024];
        try
        {
            for (int i = 0; i < entries.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var e = entries[i];
                var target = Path.GetFullPath(Path.Combine(payload, paths[i]));
                if (!target.StartsWith(payload + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Path escapes workspace.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                input.Position = e.offset;
                using var bounded = new Slice(input, e.compressedSize == 0 ? e.size : e.compressedSize);
                using Stream decoded = e.compressedSize == 0 ? bounded : new DeflateStream(bounded, CompressionMode.Decompress, true);
                long written = 0;
                int n;
                while ((n = decoded.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (n > e.size - written) throw new InvalidDataException("Decoded size exceeds manifest: " + e.path);
                    output.Write(buffer, 0, n); hash.AppendData(buffer, 0, n); written += n;
                }
                if (written != e.size || bounded.Remaining != 0) throw new InvalidDataException("Entry size mismatch: " + e.path);
                hashes.Add(new { e.path, sha256 = Convert.ToHexString(hash.GetHashAndReset()), size = written });
                if ((i + 1) % 25 == 0 || i + 1 == entries.Count) progress.Report($"Extracted {i + 1}/{entries.Count} entries.");
            }
            input.Position = 0;
            var sourceHash = Convert.ToHexString(OperationIO.Hash(input, token));
            token.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(root, "workspace.json"), JsonSerializer.Serialize(new { schema = 1, source, sourceHash, manifest, hashes }, new JsonSerializerOptions { WriteIndented = true }));
            return root;
        }
        catch (OperationCanceledException) { progress.Report("Cancelled. Partial workspace: " + root); throw; }
        catch (Exception ex)
        {
            // Leave partial output isolated; never recursively delete a potentially changed tree.
            throw new IOException("Extraction incomplete. Partial workspace: " + root + " | " + ex.Message, ex);
        }
    }
    internal sealed class Slice(Stream input, long length) : Stream
    {
        public long Remaining { get; private set; } = length;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Remaining == 0) return 0;
            int n = input.Read(buffer, offset, (int)Math.Min(count, Remaining));
            if (n == 0) throw new EndOfStreamException();
            Remaining -= n; return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
