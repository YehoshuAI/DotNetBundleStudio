using System.Text.Json;

namespace DotNetBundleStudio;

// Correlates exported text with the exact successful decompilation response.
internal sealed record CodeExportSelection(int Request, string Id, int Token, bool Il)
{
    internal bool Matches(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty("request", out var request) && request.ValueKind == JsonValueKind.Number &&
        request.TryGetInt32(out var number) && number == Request &&
        data.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == Id &&
        data.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.Number &&
        token.TryGetInt32(out var value) && value == Token &&
        data.TryGetProperty("language", out var language) && language.ValueKind == JsonValueKind.String &&
        language.GetString() == (Il ? "IL" : "C#");
}
