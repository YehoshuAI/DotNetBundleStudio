using System.Text.Json;

namespace DotNetBundleStudio;

// A delayed read-cancel must never cancel a different request or a write.
internal sealed record ReadOperationCancellation(string Kind, int Request, CancellationTokenSource Source)
{
    internal bool TryCancel(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != Kind ||
            !data.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.Number ||
            !request.TryGetInt32(out var id) || id != Request) return false;
        Source.Cancel();
        return true;
    }
}

// The host calls this on its UI thread before publishing a worker result.
// Closed or replaced registrations must not produce navigable stale tokens.
internal static class ReadScopeGuard
{
    internal static void EnsureCurrent(IReadOnlyDictionary<string,(string Path,string Hash)> current,
        string id,(string Path,string Hash) original,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(!current.TryGetValue(id,out var source)||source!=original)
            throw new InvalidDataException("Assembly closed or changed. Reopen it and retry.");
    }
    internal static void EnsureCurrent(IReadOnlyDictionary<string,(string Path,string Hash)> current,
        IReadOnlyList<MethodAnalysis.Source> original,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach(var source in original)EnsureCurrent(current,source.id,(source.path,source.fingerprint),ct);
    }
}
