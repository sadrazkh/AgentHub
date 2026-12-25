using AgentHub.Core.Data;

namespace AgentHub.Core.Pricing;

/// <summary>
/// Standard-tier list prices, USD per million tokens, for an empty price table. Every row was read on the
/// provider's own page on 2026-12-25; a row added without that must set Confirmed = false.
/// </summary>
public static class PriceSeed
{
    /// <summary>New objects on every call, ready to insert.</summary>
    public static List<ModelPrice> Defaults =>
    [
        // platform.claude.com/docs/en/about-claude/pricing
        Claude("claude-fable-5-2", 8m, 40m, 0.20m),
        Claude("claude-fable-5-1", 10m, 50m, 0.25m),
        Claude("claude-fable-5", 10m, 50m),
        Claude("claude-opus-5-6", 4m, 20m, 0.20m),
        Claude("claude-opus-5-5", 4m, 20m, 0.20m),
        Claude("claude-opus-5", 5m, 25m),
        Claude("claude-opus-4-8", 5m, 25m),
        Claude("claude-opus-4-7", 5m, 25m),
        Claude("claude-opus-4-6", 5m, 25m),
        Claude("claude-sonnet-5-6", 2m, 10m, 0.10m),
        Claude("claude-sonnet-5-5", 2m, 10m, 0.10m),
        Claude("claude-sonnet-5", 2m, 10m),
        Claude("claude-sonnet-4-6", 3m, 15m),
        Claude("claude-haiku-5-5", 0.10m, 0.50m), // prompts over 100k tokens: see PriceRules
        Claude("claude-haiku-4-5", 1m, 5m),

        // developers.openai.com/api/docs/pricing. Cache writes are charged from gpt-5.6 on (30m 1.25x, 12h 2.5x);
        // before that they cost the same as input. Prompts over 272k tokens: see PriceRules.
        Gpt("gpt-6.3-astra", 8m, 0.40m, 40m, true),
        Gpt("gpt-6.2-astra", 8m, 0.40m, 40m, true),
        Gpt("gpt-6-astra", 10m, 1m, 50m, true),
        Gpt("gpt-6.2-sol", 2m, 0.10m, 10m, true),
        Gpt("gpt-6.1-sol", 2m, 0.10m, 10m, true),
        Gpt("gpt-6-sol", 2m, 0.20m, 10m, true),
        Gpt("gpt-6.1-terra", 1m, 0.05m, 5m, true),
        Gpt("gpt-6-luna", 0.10m, 0.01m, 0.50m, true),
        Gpt("gpt-5.6", 5m, 0.50m, 30m, true), // alias of gpt-5.6-sol
        Gpt("gpt-5.6-sol", 5m, 0.50m, 30m, true),
        Gpt("gpt-5.6-terra", 2m, 0.20m, 12m, true),
        Gpt("gpt-5.6-luna", 0.20m, 0.02m, 1.20m, true),
        Gpt("gpt-5.5", 5m, 0.50m, 30m, false),
        Gpt("gpt-5.4", 2.50m, 0.25m, 15m, false),
        Gpt("gpt-5.4-mini", 0.75m, 0.075m, 4.50m, false),
        Gpt("gpt-5.4-nano", 0.20m, 0.02m, 1.25m, false),
        Gpt("gpt-5.3-codex", 1.75m, 0.175m, 14m, false),
        Gpt("gpt-5.2", 1.75m, 0.175m, 14m, false),
        Gpt("gpt-5.1", 1.25m, 0.125m, 10m, false),
        // OpenAI's image tool. The one rate covers its text input too, which costs $5: a little too much, never too little.
        Gpt("gpt-image-*", 8m, 2m, 30m, false),

        // aistudio.google.com/docs/pricing. gemini-3.8-flash and 3.6-flash are half price until the end of 2026;
        // the price from 2027 on is used. gemini-3.1-pro over 200k tokens: see PriceRules.
        // Gemini 4 starts charging cache writes (1.25x) on 2027-01-12. The API reference has no count for them yet,
        // so until the parser can read one they are priced as plain input.
        Gemini("gemini-4-carbon", 4m, 0.20m, 20m, 1.25m),
        Gemini("gemini-4-neon", 3m, 0.15m, 15m, 1.25m),
        Gemini("gemini-4-hydrogen", 1.50m, 0.075m, 7.50m, 1.25m),
        Gemini("gemini-helium", 1.50m, 0.075m, 7.50m, 1.25m), // the deprecations page lists it among the Gemini 4 models
        Gemini("gemini-3.8-flash", 1.50m, 0.15m, 7.50m),
        Gemini("gemini-3.6-flash", 1.50m, 0.15m, 7.50m),
        Gemini("gemini-3.5-flash-lite", 0.30m, 0.03m, 2.50m),
        Gemini("gemini-3.1-pro-preview", 2m, 0.20m, 12m),
        Gemini("gemini-3.1-pro-preview-customtools", 2m, 0.20m, 12m),
        Gemini("gemini-3.1-flash-lite", 0.25m, 0.025m, 1.50m),
        Gemini("gemini-3-flash-preview", 0.50m, 0.05m, 3m),
    ];

    private static ModelPrice Claude(string model, decimal input, decimal output, decimal? cacheRead = null) => new()
    {
        Provider = ProviderKind.Anthropic, ModelPattern = model, InputPerM = input, OutputPerM = output, Confirmed = true,
        CacheReadPerM = cacheRead ?? input * 0.1m, CacheWritePerM = input * 1.25m, CacheWrite1hPerM = input * 2m,
    };

    private static ModelPrice Gpt(string model, decimal input, decimal cached, decimal output, bool chargesWrites) => new()
    {
        Provider = ProviderKind.OpenAI, ModelPattern = model, InputPerM = input, OutputPerM = output, CacheReadPerM = cached, Confirmed = true,
        CacheWritePerM = chargesWrites ? input * 1.25m : input, CacheWrite1hPerM = chargesWrites ? input * 2.5m : input,
    };

    private static ModelPrice Gemini(string model, decimal input, decimal cached, decimal output, decimal writeFactor = 1m) => new()
    {
        Provider = ProviderKind.Gemini, ModelPattern = model, InputPerM = input, OutputPerM = output, CacheReadPerM = cached, Confirmed = true,
        CacheWritePerM = input * writeFactor, CacheWrite1hPerM = input * writeFactor,
    };
}
