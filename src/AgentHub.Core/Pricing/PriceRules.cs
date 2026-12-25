using AgentHub.Core.Data;
using AgentHub.Core.Limits;

namespace AgentHub.Core.Pricing;

/// <summary>
/// Published surcharges that do not fit a <see cref="ModelPrice"/> row. They are factors on the row,
/// so a price edited in the panel still scales. Read from the providers' pricing pages, December 2026.
/// </summary>
public static class PriceRules
{
    private const decimal AnthropicWebSearchUsd = 0.01m, OpenAiWebSearchUsd = 0.01m, OpenAiFileSearchUsd = 0.0025m;

    /// <summary>OpenAI's introductory Ultrafast price ends with February 2027, Pacific time.</summary>
    private static readonly DateTime UltrafastFullPriceFrom = new(2027, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    private static readonly (ProviderKind Provider, string Pattern, long Above, decimal Input, decimal Output)[] LongPrompt =
    [
        (ProviderKind.Anthropic, "claude-haiku-5-5", 100_000, 5m, 5m),
        (ProviderKind.OpenAI, "gpt-6*", 272_000, 2m, 1.5m),
        (ProviderKind.OpenAI, "gpt-5.6", 272_000, 2m, 1.5m),
        (ProviderKind.OpenAI, "gpt-5.6-sol", 272_000, 2m, 1.5m),
        (ProviderKind.OpenAI, "gpt-5.6-terra", 272_000, 2m, 1.5m),
        (ProviderKind.OpenAI, "gpt-5.6-luna", 272_000, 2m, 1.5m),
        (ProviderKind.OpenAI, "gpt-5.5", 272_000, 2m, 1.5m),
        (ProviderKind.OpenAI, "gpt-5.4", 272_000, 2m, 1.5m),
        (ProviderKind.Gemini, "gemini-3.1-pro-preview*", 200_000, 2m, 1.5m),
    ];

    /// <summary>The whole request moves to the higher rate once its prompt passes the threshold.</summary>
    public static (decimal Input, decimal Output) LongPromptFactors(ProviderKind provider, string model, long promptTokens)
    {
        foreach (var r in LongPrompt)
            if (r.Provider == provider && promptTokens > r.Above && ModelPattern.Matches(r.Pattern, model)) return (r.Input, r.Output);
        return (1m, 1m);
    }

    /// <param name="speed">usage.speed</param>
    /// <param name="geo">usage.inference_geo</param>
    public static decimal AnthropicFactor(string? speed, string? geo) =>
        (speed == "fast" ? 2m : 1m) * (geo == "us" ? 1.1m : 1m);

    /// <param name="tier">service_tier of the response</param>
    public static decimal OpenAiFactor(string model, string? tier, DateTime nowUtc) => tier switch
    {
        "ultrafast" => nowUtc < UltrafastFullPriceFrom && (ModelPattern.Matches("gpt-6.2-astra", model) || ModelPattern.Matches("gpt-6.2-sol", model)) ? 3m : 6m,
        "priority" or "fast" => ModelPattern.Matches("gpt-5.5", model) ? 2.5m : 2m,
        "flex" => 0.5m,
        _ => 1m,
    };

    /// <param name="tier">usageMetadata.serviceTier</param>
    public static decimal GeminiFactor(string? tier) => tier?.ToLowerInvariant() switch
    {
        "priority" => 1.8m,
        "flex" => 0.5m,
        _ => 1m,
    };

    /// <summary>
    /// Fees per call of the provider's own tools; speed and region surcharges do not apply to them. Gemini bills searches
    /// too, but its replies do not say how many (aistudio.google.com/docs/google-search, "Counting billed search queries").
    /// </summary>
    public static decimal ToolFees(ProviderKind provider, TokenUsage u) => provider switch
    {
        ProviderKind.Anthropic => u.WebSearches * AnthropicWebSearchUsd,
        ProviderKind.OpenAI => u.WebSearches * OpenAiWebSearchUsd + u.FileSearches * OpenAiFileSearchUsd,
        _ => 0m,
    };
}
