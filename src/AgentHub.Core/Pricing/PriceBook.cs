using AgentHub.Core.Data;
using AgentHub.Core.Limits;

namespace AgentHub.Core.Pricing;

/// <summary>Tokens of one model call, as billed.</summary>
public sealed record TokenUsage
{
    /// <summary>Uncached input only.</summary>
    public long Input { get; init; }
    public long Output { get; init; }
    public long CacheRead { get; init; }
    /// <summary>All cache writes, both lifetimes.</summary>
    public long CacheWrite { get; init; }
    /// <summary>The part of <see cref="CacheWrite"/> with the long lifetime (1h; 12h at OpenAI).</summary>
    public long CacheWriteLong { get; init; }
    /// <summary>Speed tier or region surcharge reported by the provider. 1 = standard.</summary>
    public decimal RateFactor { get; init; } = 1m;
    public long WebSearches { get; init; }

    public long Prompt => Input + CacheRead + CacheWrite;
    public long Total => Prompt + Output;
}

/// <summary>Immutable price list. Most specific pattern wins (longest, not counting wildcards).</summary>
public sealed class PriceBook(IEnumerable<ModelPrice> prices)
{
    private readonly ModelPrice[] _entries = [.. prices
        .OrderByDescending(p => p.ModelPattern.Count(c => c is not ('*' or '?')))
        .ThenByDescending(p => ModelPattern.IsExact(p.ModelPattern))];

    public IReadOnlyList<ModelPrice> Entries => _entries;

    public ModelPrice? Find(ProviderKind provider, string model) =>
        Array.Find(_entries, p => p.Provider == provider && ModelPattern.Matches(p.ModelPattern, model));

    /// <summary>Null when the model has no price.</summary>
    public decimal? Cost(ProviderKind provider, string model, TokenUsage u, decimal multiplier = 1m)
    {
        if (Find(provider, model) is not { } p) return null;
        var (input, output) = PriceRules.LongPromptFactors(provider, model, u.Prompt);
        var shortWrites = u.CacheWrite - u.CacheWriteLong;
        var perMillion =
            (u.Input * p.InputPerM + u.CacheRead * p.CacheReadPerM + shortWrites * p.CacheWritePerM + u.CacheWriteLong * p.CacheWrite1hPerM) * input
            + u.Output * p.OutputPerM * output;
        var searches = provider == ProviderKind.Anthropic ? u.WebSearches * PriceRules.AnthropicWebSearchUsd : 0m;
        return (perMillion / 1_000_000m * u.RateFactor + searches) * multiplier;
    }
}
