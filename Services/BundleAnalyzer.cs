using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace DotNetBundleStudio;

internal static class BundleAnalyzer
{
    private static readonly byte[] Signature = Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");
    internal sealed record Entry(string path, byte type, long offset, long size, long compressedSize)
    {
        public string kind => type switch { 0 => "Other", 1 => "Assembly", 2 => "Native", 3 => "Deps JSON", 4 => "Runtime config", 5 => "Symbols", _ => "Unknown" };
    }
    internal static object Analyze(string path, CancellationToken token = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Analyze(stream, out _, token);
    }
    internal static object Analyze(FileStream stream, out List<Entry>? validatedEntries, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        validatedEntries = null;
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true), true);
        string format = "Unknown", architecture = "Unknown";
        try { using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen); format = pe.PEHeaders.PEHeader?.Magic.ToString() ?? "Unknown"; architecture = pe.PEHeaders.CoffHeader.Machine.ToString(); } catch (BadImageFormatException) { }
        stream.Position = 0;
        var buffer = new byte[1024 * 1024 + 39]; int carry = 0; long marker = -1, header = -1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int n = stream.Read(buffer, carry, buffer.Length - carry); if (n == 0) break;
            int length = carry + n; long start = stream.Position - length;
            for (int i = 8; i <= length - Signature.Length; i++)
            {
                if (buffer[i] != Signature[0] || !buffer.AsSpan(i, Signature.Length).SequenceEqual(Signature)) continue;
                long candidate = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(i - 8, 8));
                if (candidate <= start + i || candidate > stream.Length - 12) continue;
                if (marker >= 0 && marker != start + i) throw new InvalidDataException("Multiple plausible bundle markers.");
                marker = start + i; header = candidate;
            }
            carry = Math.Min(39, length); Buffer.BlockCopy(buffer, length - carry, buffer, 0, carry);
        }
        if (marker < 0) return new { status = "No bundle detected", format, architecture };
        stream.Position = header;
        uint major = reader.ReadUInt32(), minor = reader.ReadUInt32(); int count = reader.ReadInt32();
        string version = $"{major}.{minor}";
        if (minor != 0 || major is not (1 or 2 or 6)) return new { status = "Unsupported bundle version", format, architecture, version, header };
        if (count < 0 || count > 50000 || count > (stream.Length - stream.Position) / 18) throw new InvalidDataException("Invalid entry count.");
        string id = ReadString(reader); ulong flags = 0;
        if (major >= 2) { for (int i = 0; i < 4; i++) reader.ReadInt64(); flags = reader.ReadUInt64(); }
        var entries = new List<Entry>(count);
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            long offset = reader.ReadInt64(), size = reader.ReadInt64(), compressed = major >= 6 ? reader.ReadInt64() : 0;
            byte type = reader.ReadByte(); string name = ReadString(reader); long stored = compressed == 0 ? size : compressed;
            if (offset < 0 || size < 0 || compressed < 0 || offset > header || stored > header - offset) throw new InvalidDataException("Entry outside bundle data.");
            entries.Add(new Entry(name, type, offset, size, compressed));
        }
        string entry = "Unknown"; string framework = "Unknown";
        // Runtimeconfig and deps names are hints, not proof of the host entry point.
        var configs = entries.Where(x => x.type == 4 && x.path.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (configs.Length == 1)
        {
            var config = configs[0]; string stem = config.path[..^".runtimeconfig.json".Length];
            var matches = entries.Where(x => x.type == 1 && (x.path == stem + ".dll" || x.path == stem + ".exe")).ToArray();
            if (matches.Length == 1) entry = matches[0].path + " (candidate)";
            if (config.compressedSize == 0 && config.size <= 1024 * 1024)
            {
                try { stream.Position = config.offset; using var json = JsonDocument.Parse(reader.ReadBytes((int)config.size)); if (json.RootElement.TryGetProperty("runtimeOptions", out var options) && options.TryGetProperty("tfm", out var tfm) && tfm.ValueKind == JsonValueKind.String) framework = tfm.GetString() ?? "Unknown"; } catch (JsonException) { }
            }
        }
        token.ThrowIfCancellationRequested();
        validatedEntries = entries;
        return new { status = "Bundle detected", format, architecture, version, header, marker, id, flags = $"0x{flags:X}", count, entry, framework, compressed = entries.Count(x => x.compressedSize > 0), entries };
    }
    private static string ReadString(BinaryReader reader)
    {
        int length = reader.Read7BitEncodedInt(); if (length < 0 || length > 16384) throw new InvalidDataException("Invalid manifest string length.");
        byte[] bytes = reader.ReadBytes(length); if (bytes.Length != length) throw new EndOfStreamException(); return new UTF8Encoding(false, true).GetString(bytes);
    }
}
