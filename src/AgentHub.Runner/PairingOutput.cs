using System.Text.Json;
using AgentHub.Core.Workspaces;

namespace AgentHub.Runner;

public static class PairingOutput
{
    public static IReadOnlyList<string> Command(string publicBaseUrl) =>
        ["t3", "auth", "pairing", "create", "--json", "--ttl", "5m", "--label", "agenthub",
         "--base-url", publicBaseUrl, "--base-dir", WorkspaceContainer.T3BaseDir];

    /// <summary>Reads what `t3 auth pairing create --json` printed. Null when it holds no usable link.</summary>
    public static PairingResult? Parse(string stdout)
    {
        // A notice may come before the document.
        var start = stdout.IndexOf('{');
        var end = stdout.LastIndexOf('}');
        if (start < 0 || end < start) return null;
        try
        {
            using var document = JsonDocument.Parse(stdout.AsMemory(start, end - start + 1));
            var root = document.RootElement;
            return root.TryGetProperty("pairUrl", out var url) && PairUrl(url) is { } link
                && root.TryGetProperty("expiresAt", out var expires) && expires.TryGetDateTimeOffset(out var at)
                ? new PairingResult(link, at.UtcDateTime)
                : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? PairUrl(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
        && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.Fragment.StartsWith("#token=", StringComparison.Ordinal)
            ? value.GetString()
            : null;
}
