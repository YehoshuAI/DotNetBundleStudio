using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace DotNetBundleStudio;
internal static class ResourceInspector
{
    internal const int MaxSize = 64 * 1024 * 1024;
    internal static BlobReader Data(PEReader pe, ManifestResource r)
    {
        if (!r.Implementation.IsNil) throw new InvalidDataException("External resource.");
        var dir = pe.PEHeaders.CorHeader!.ResourcesDirectory;
        long offset = r.Offset;
        if (dir.RelativeVirtualAddress <= 0 || offset < 0 || offset > (long)dir.Size - 4) throw new BadImageFormatException("Invalid resource offset.");
        var block = pe.GetSectionData(dir.RelativeVirtualAddress);
        if (offset > block.Length - 4L) throw new BadImageFormatException("Resource outside section.");
        var reader = block.GetReader((int)offset, Math.Min(dir.Size, block.Length) - (int)offset);
        int size = reader.ReadInt32();
        if (size < 0 || size > reader.RemainingBytes) throw new BadImageFormatException("Invalid resource length.");
        return block.GetReader((int)offset + 4, size);
    }
    internal static object[] List(PEReader pe, MetadataReader md) => md.ManifestResources.Take(1000).Select(h => {
        var r = md.GetManifestResource(h); var name = md.GetString(r.Name); int? size = null; string? error = null;
        if (r.Implementation.IsNil) try { size = Data(pe,r).Length; } catch (BadImageFormatException ex) { error = ex.Message; }
        return (object)new { token = MetadataTokens.GetToken(h), name = name.Length > 1024 ? name[..1024] : name, location = r.Implementation.IsNil ? "Embedded" : "External", attributes = r.Attributes.ToString(), size, error };
    }).ToArray();
    internal static string SafeName(string name, int token)
    {
        var safe = new string(name.Take(120).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray()).Trim('.');
        return $"{token:X8}-{(safe.Length == 0 ? "resource.bin" : safe)}";
    }
    internal static string Fingerprint(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
    }
    internal static object Preview(PEReader pe, ManifestResource r, string? entry = null)
    {
        var data = Data(pe,r); int size = data.Length;
        if (size > MaxSize) throw new InvalidDataException("Resource exceeds preview limit.");
        var bytes = data.ReadBytes(size);
        var records = new List<object>(); string? recordError = null; string? recordType = null;
        if (bytes.Length >= 4 && BitConverter.ToUInt32(bytes,0) == 0xBEEFCACE)
        {
            try {
                using var reader = new System.Resources.ResourceReader(new MemoryStream(bytes,false));
                var enumerator = reader.GetEnumerator();
                while (records.Count < 1000 && enumerator.MoveNext()) {
                    var name = (string)enumerator.Key;
                    reader.GetResourceData(name,out var type,out var raw);
                    records.Add(new { name, type, size = raw.Length });
                }
                if (entry != null) { reader.GetResourceData(entry,out recordType,out bytes); size = bytes.Length; }
            } catch (Exception ex) { if (entry != null) throw; recordError = ex.Message; }
        } else if (entry != null) throw new InvalidDataException("Not a .resources container.");
        var sample = bytes.AsSpan(0,Math.Min(bytes.Length,16384)).ToArray();
        string? text = null; string encoding = "UTF-8";
        try {
            Encoding decoder = new UTF8Encoding(false,true); int skip = 0;
            if (sample.AsSpan().StartsWith(new byte[]{255,254})) { decoder = new UnicodeEncoding(false,true,true); skip=2; encoding="UTF-16 LE"; }
            else if (sample.AsSpan().StartsWith(new byte[]{254,255})) { decoder = new UnicodeEncoding(true,true,true); skip=2; encoding="UTF-16 BE"; }
            else if (sample.AsSpan().StartsWith(new byte[]{239,187,191})) skip=3;
            var value = decoder.GetString(sample,skip,sample.Length-skip);
            if (!value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) text=value;
        } catch (DecoderFallbackException) { }
        string? image = null;
        if (bytes.Length <= 2*1024*1024 && entry == null) {
            string? mime = bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}) ? "image/png" : bytes.AsSpan().StartsWith(new byte[]{255,216,255}) ? "image/jpeg" : bytes.AsSpan().StartsWith("GIF8"u8) ? "image/gif" : bytes.AsSpan().StartsWith("BM"u8) ? "image/bmp" : bytes.AsSpan().StartsWith(new byte[]{0,0,1,0}) ? "image/x-icon" : null;
            if (mime != null) image = "data:"+mime+";base64,"+Convert.ToBase64String(bytes);
        }
        var hex = new StringBuilder(); for (int i=0;i<Math.Min(sample.Length,4096);i+=16) hex.AppendLine($"{i:X8}  {Convert.ToHexString(sample.AsSpan(i,Math.Min(16,sample.Length-i)))}");
        return new { size, text, encoding, image, records, recordError, recordType, hex = hex.ToString(), truncated = size > 4096 };
    }
    internal static void Export(PEReader pe, ManifestResource r, string path, CancellationToken cancel = default, string? entry = null)
    {
        var data = Data(pe,r); if (data.Length > MaxSize) throw new InvalidDataException("Resource exceeds 64 MiB export limit.");
        byte[]? raw = null;
        if (entry != null) { using var reader = new System.Resources.ResourceReader(new MemoryStream(data.ReadBytes(data.Length),false)); reader.GetResourceData(entry,out _,out raw); }
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try { if(raw != null) { for(int i=0;i<raw.Length;i+=65536) { cancel.ThrowIfCancellationRequested(); output.Write(raw,i,Math.Min(65536,raw.Length-i)); } } else while(data.RemainingBytes > 0) { cancel.ThrowIfCancellationRequested(); output.Write(data.ReadBytes(Math.Min(65536,data.RemainingBytes))); } cancel.ThrowIfCancellationRequested(); }
        catch { output.Dispose(); File.Delete(path); throw; }
    }
}
