using System.Reflection.PortableExecutable;
using System.Text;
namespace DotNetBundleStudio;
internal static class AppHostTemplate
{
    private static readonly byte[] Marker = Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");
    private static readonly byte[] Placeholder = Encoding.ASCII.GetBytes("c3ab8ff13720e8ad9047dd39466b3c8974e592c2fa383d4a3960714caef0c4f2");
    internal static (byte[] bytes, long marker) Prepare(FileStream original, long prefix, string path, string entry)
    {
        if (prefix <= 0 || prefix > 64 * 1024 * 1024) throw new InvalidDataException("Unsupported original host size.");
        using var template = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (template.Length <= 0 || template.Length > 64 * 1024 * 1024) throw new InvalidDataException("Unsupported template size.");
        original.Position = 0;
        using var a = new PEReader(original, PEStreamOptions.LeaveOpen);
        using var b = new PEReader(template, PEStreamOptions.LeaveOpen);
        var ah = a.PEHeaders.PEHeader ?? throw new InvalidDataException("Original is not PE.");
        var bh = b.PEHeaders.PEHeader ?? throw new InvalidDataException("Template is not PE.");
        if (a.PEHeaders.CoffHeader.Machine != b.PEHeaders.CoffHeader.Machine || ah.Magic != bh.Magic || ah.Subsystem != bh.Subsystem || a.HasMetadata || b.HasMetadata || bh.CertificateTableDirectory.Size != 0 || bh.CertificateTableDirectory.RelativeVirtualAddress != 0) throw new InvalidDataException("Incompatible native host architecture, subsystem or signature.");
        // Conservative compatibility gate: require identical executable section bytes.
        var ac = a.PEHeaders.SectionHeaders.Where(s => (s.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0).ToArray();
        var bc = b.PEHeaders.SectionHeaders.Where(s => (s.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0).ToArray();
        if (ac.Length == 0 || ac.Length != bc.Length) throw new InvalidDataException("Host code sections differ.");
        for (int i = 0; i < ac.Length; i++)
        {
            var x = ac[i]; var y = bc[i];
            if (x.Name != y.Name || x.VirtualAddress != y.VirtualAddress || x.SizeOfRawData != y.SizeOfRawData || x.SizeOfRawData <= 0 || x.PointerToRawData < 0 || y.PointerToRawData < 0 || (long)x.PointerToRawData + x.SizeOfRawData > prefix || (long)y.PointerToRawData + y.SizeOfRawData > template.Length) throw new InvalidDataException("Host code layout differs.");
            byte[] left = new byte[x.SizeOfRawData], right = new byte[y.SizeOfRawData];
            original.Position = x.PointerToRawData; original.ReadExactly(left); template.Position = y.PointerToRawData; template.ReadExactly(right);
            if (!left.AsSpan().SequenceEqual(right)) throw new InvalidDataException("Host native code differs; compatibility not established.");
        }
        template.Position = 0; byte[] bytes = new byte[(int)template.Length]; template.ReadExactly(bytes);
        int m = Unique(bytes, Marker), p = Unique(bytes, Placeholder);
        if (m < 8 || !bytes.AsSpan(m-8,8).SequenceEqual(new byte[8])) throw new InvalidDataException("Template must be an unbundled host.");
        byte[] name = Encoding.UTF8.GetBytes(entry);
        if (name.Length == 0 || name.Length >= 1024 || p > bytes.Length-1024 || (p < m+32 && p+1024 > m-8)) throw new InvalidDataException("Invalid application path field.");
        if (bytes.AsSpan(p+Placeholder.Length,1024-Placeholder.Length).IndexOfAnyExcept((byte)0) >= 0) throw new InvalidDataException("Template application path field is not empty.");
        bytes.AsSpan(p,1024).Clear(); name.CopyTo(bytes,p);
        return (bytes,m);
    }
    // Positive evidence of an unpatched SDK application-path field, not merely a missing heuristic match.
    internal static bool HasUnpatchedPath(FileStream input, long prefix)
    {
        if (prefix <= 0 || prefix > 64 * 1024 * 1024) return false;
        input.Position = 0;
        byte[] bytes = new byte[(int)prefix]; input.ReadExactly(bytes);
        int p = bytes.AsSpan().IndexOf(Placeholder);
        return p >= 0 && p <= bytes.Length - 1024 &&
            bytes.AsSpan(p + 1).IndexOf(Placeholder) < 0 &&
            bytes.AsSpan(p + Placeholder.Length, 1024 - Placeholder.Length).IndexOfAnyExcept((byte)0) < 0;
    }
    private static int Unique(byte[] bytes, byte[] value)
    {
        int i = bytes.AsSpan().IndexOf(value);
        if (i < 0 || bytes.AsSpan(i+1).IndexOf(value) >= 0) throw new InvalidDataException("Missing or ambiguous host template marker.");
        return i;
    }
}
