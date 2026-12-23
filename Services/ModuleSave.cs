using System.Reflection.PortableExecutable;

namespace DotNetBundleStudio;

internal static class ModuleSave
{
    internal sealed record Result(string Hash, object Inspection, string? Backup);
    internal static Result Write(string source, string expectedHash, string destination, byte[] image, bool same, bool backupEnabled,
        CancellationToken token = default, string? backupDirectory = null)
    {
        token.ThrowIfCancellationRequested();
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (same != string.Equals(source, destination, comparison))
            throw new InvalidDataException("Save mode does not match source and destination paths.");
        var directory = Path.GetDirectoryName(destination)!;
        BundleRepacker.CheckPath(source);
        BundleRepacker.CheckPath(directory);
        if (!same && Path.Exists(destination)) throw new IOException("Choose a new output filename; an existing file will not be overwritten.");
        var temp = Path.Combine(directory, ".studio-" + Guid.NewGuid().ToString("N") + ".tmp");
        string? backup = null;
        bool tempCreated = false, backupCreated = false, commitAttempted = false, committed = false;
        try
        {
            using (var original = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!string.Equals(Convert.ToHexString(OperationIO.Hash(original, token)), expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Original assembly changed. Reopen it before saving.");
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    tempCreated = true;
                    using var bytes = new MemoryStream(image, false);
                    OperationIO.Copy(bytes, output, token);
                    output.Flush(true);
                }
                token.ThrowIfCancellationRequested();
                using (var input = File.OpenRead(temp))
                using (var pe = new PEReader(input))
                    if (!pe.HasMetadata || pe.PEHeaders.CorHeader == null) throw new InvalidDataException("Invalid managed output.");
                var inspection = AssemblyInspector.Inspect(temp);
                token.ThrowIfCancellationRequested();
                string hash;
                using (var input = File.OpenRead(temp)) hash = Convert.ToHexString(OperationIO.Hash(input, token));
                if (same && backupEnabled)
                {
                    var folder = Path.GetFullPath(backupDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DotNetBundleStudio", "Backups"));
                    Directory.CreateDirectory(folder);
                    BundleRepacker.CheckPath(folder);
                    backup = Path.Combine(folder, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(source));
                    original.Position = 0;
                    using (var copy = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        backupCreated = true;
                        OperationIO.Copy(original, copy, token);
                        copy.Flush(true);
                    }
                    using var verify = File.OpenRead(backup);
                    if (!string.Equals(Convert.ToHexString(OperationIO.Hash(verify, token)), expectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Backup verification failed.");
                }
                // Last cancel point: after invoking the atomic commit operation,
                // report success if it completed, even if cancellation arrived late.
                BundleRepacker.CheckPath(source);
                BundleRepacker.CheckPath(directory);
                // Re-open the named path: a different file may have been
                // substituted while the original handle was held.
                using (var current = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    if (!string.Equals(Convert.ToHexString(OperationIO.Hash(current, token)), expectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Original assembly changed before commit. Reopen it before saving.");
                token.ThrowIfCancellationRequested();
                commitAttempted = true;
                if (same) File.Replace(temp, destination, null);
                else File.Move(temp, destination, false);
                committed = true;
                return new(hash, inspection, backup);
            }
        }
        finally
        {
            if (tempCreated && !committed && File.Exists(temp)) File.Delete(temp);
            // Keep a verified backup after a replacement attempt, since it may
            // be needed for recovery. Remove partial or pre-commit backups.
            if (backupCreated && !commitAttempted && backup != null && File.Exists(backup)) File.Delete(backup);
        }
    }
}
