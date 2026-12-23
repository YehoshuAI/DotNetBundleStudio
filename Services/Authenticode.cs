using System.Reflection.PortableExecutable;
namespace DotNetBundleStudio;
internal static class Authenticode
{
    internal static bool Present(string path)
    {
        using var input = File.OpenRead(path);
        using var pe = new PEReader(input);
        var h = pe.PEHeaders.PEHeader ?? throw new InvalidDataException("Only Windows PE hosts are supported.");
        return h.CertificateTableDirectory.Size != 0 || h.CertificateTableDirectory.RelativeVirtualAddress != 0;
    }
    internal static (long Offset, int Size, long Directory, long Checksum) Inspect(FileStream input)
    {
        input.Position = 0;
        using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
        var h = pe.PEHeaders.PEHeader ?? throw new InvalidDataException("Only Windows PE hosts are supported.");
        long offset = h.CertificateTableDirectory.RelativeVirtualAddress;
        int size = h.CertificateTableDirectory.Size;
        if (offset == 0 && size == 0) return default;
        if (offset <= 0 || size < 8 || offset % 8 != 0 || size % 8 != 0 || offset + size != input.Length) throw new InvalidDataException("Unsupported certificate table layout.");
        long optional = pe.PEHeaders.PEHeaderStartOffset;
        long directory = optional + (h.Magic == PEMagic.PE32Plus ? 112 : 96) + 32;
        input.Position = offset;
        using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, true);
        while (input.Position < input.Length)
        {
            long start = input.Position;
            uint length = reader.ReadUInt32(); ushort revision = reader.ReadUInt16(); ushort type = reader.ReadUInt16();
            long aligned = ((long)length + 7) & ~7L;
            if (length < 8 || aligned > input.Length - start || revision != 0x200 || type != 2) throw new InvalidDataException("Unsupported WIN_CERTIFICATE record.");
            input.Position = start + aligned;
        }
        return (offset, size, directory, optional + 64);
    }
}
