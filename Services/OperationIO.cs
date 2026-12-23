using System.Security.Cryptography;
namespace DotNetBundleStudio;
internal static class OperationIO
{
    internal static void Copy(Stream source, Stream target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] buffer = new byte[128 * 1024]; int n;
        while ((n = source.Read(buffer, 0, buffer.Length)) != 0) { token.ThrowIfCancellationRequested(); target.Write(buffer, 0, n); }
        token.ThrowIfCancellationRequested();
    }
    internal static byte[] Hash(Stream source, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        token.ThrowIfCancellationRequested();
        byte[] buffer = new byte[128 * 1024]; int n;
        while ((n = source.Read(buffer, 0, buffer.Length)) != 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, n); }
        token.ThrowIfCancellationRequested(); return hash.GetHashAndReset();
    }
}
