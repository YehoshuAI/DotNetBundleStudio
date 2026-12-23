using dnlib.DotNet;
using System.Security.Cryptography;

namespace DotNetBundleStudio;

// Shared read-only, fingerprint-bound input for metadata and IL analysis.
internal static class AssemblySnapshot
{
    internal const long MaxModuleBytes=128L*1024*1024;
    internal const long MaxTotalBytes=256L*1024*1024;
    internal static ModuleDefMD Open(string path,string fingerprint,ref long totalBytes,CancellationToken ct)
    {
        return Load(ReadVerified(path,fingerprint,ref totalBytes,ct));
    }
    internal static byte[] ReadVerified(string path,string fingerprint,ref long totalBytes,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream=File.OpenRead(path);
        long length=stream.Length;
        if(length>MaxModuleBytes||totalBytes<0||totalBytes>MaxTotalBytes-length)
            throw new InvalidDataException("Assembly analysis size limit exceeded (128 MiB per module, 256 MiB total).");
        totalBytes+=length;
        var bytes=new byte[checked((int)length)];
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int read=0;
        while(read<bytes.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n=stream.Read(bytes,read,Math.Min(128*1024,bytes.Length-read));
            if(n==0)throw new EndOfStreamException("Assembly changed during analysis.");
            hash.AppendData(bytes,read,n);
            read+=n;
        }
        if(stream.ReadByte()!=-1)throw new InvalidDataException("Assembly changed during analysis.");
        if(!string.Equals(Convert.ToHexString(hash.GetHashAndReset()),fingerprint,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Assembly changed. Reopen "+Path.GetFileName(path)+" before analyzing.");
        ct.ThrowIfCancellationRequested();
        return bytes;
    }
    internal static ModuleDefMD Load(byte[] bytes)
    {
        var options=new ModuleCreationOptions(new ModuleContext(NullResolver.Instance,NullResolver.Instance)){TryToLoadPdbFromDisk=false};
        return ModuleDefMD.Load(bytes,options);
    }
}
