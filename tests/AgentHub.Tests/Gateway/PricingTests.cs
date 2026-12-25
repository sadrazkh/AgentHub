using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Pricing;
using AgentHub.Web.Gateway;

namespace AgentHub.Tests.Gateway;

public class PricingTests
{
    private static readonly PriceBook Book = new(PriceSeed.Defaults);

    [Theory]
    [InlineData("*", "anything", true)]
    [InlineData("claude-*-5", "claude-opus-5", true)]
    [InlineData("claude-*-5", "claude-opus-5-6", false)]
    [InlineData("claude-opus-5", "claude-opus-5-20260101", true)]
    [InlineData("claude-opus-5", "claude-opus-5-6", false)]
    [InlineData("gpt-5.4", "gpt-5.4-2026-03-17", true)]
    [InlineData("gpt-5.4", "gpt-5.4-mini", false)]
    [InlineData("GPT-?.4", "gpt-5.4", true)]
    public void Patterns(string pattern, string model, bool match) => Assert.Equal(match, ModelPattern.Matches(pattern, model));

    [Fact]
    public void Longest_pattern_wins()
    {
        static ModelPrice P(string pattern, decimal input) => new() { Provider = ProviderKind.OpenAI, ModelPattern = pattern, InputPerM = input };
        var book = new PriceBook([P("*", 1), P("gpt-*", 2), P("gpt-5*", 3), P("gpt-5", 4)]);
        Assert.Equal(4, book.Find(ProviderKind.OpenAI, "gpt-5")!.InputPerM);
        Assert.Equal(3, book.Find(ProviderKind.OpenAI, "gpt-5-x")!.InputPerM);
        Assert.Equal(2, book.Find(ProviderKind.OpenAI, "gpt-4")!.InputPerM);
        Assert.Null(book.Find(ProviderKind.Gemini, "gpt-5"));
    }

    [Fact]
    public void Every_token_kind_has_its_price()
    {
        var u = new TokenUsage { Input = 1_000_000, Output = 1_000_000, CacheRead = 1_000_000, CacheWrite = 3_000_000, CacheWriteLong = 1_000_000 };
        // 4 + 20 + 0.20 + 2 x 5 (5m) + 8 (1h)
        Assert.Equal(42.20m, Book.Cost(ProviderKind.Anthropic, "claude-opus-5-6", u));
        Assert.Equal(21.10m, Book.Cost(ProviderKind.Anthropic, "claude-opus-5-6", u, 0.5m));
        Assert.Null(Book.Cost(ProviderKind.Anthropic, "claude-unknown", u));
    }

    [Fact]
    public void Long_prompts_cost_more_where_the_provider_says_so()
    {
        Assert.Equal(0.01m, Book.Cost(ProviderKind.Anthropic, "claude-haiku-5-5", new() { Input = 50_000, CacheRead = 0, CacheWrite = 0, Output = 10_000 }));
        // 100,001 prompt tokens: five times the rate on everything.
        Assert.Equal((1 * 0.10m + 100_000 * 0.01m) * 5 / 1_000_000m, Book.Cost(ProviderKind.Anthropic, "claude-haiku-5-5", new() { Input = 1, CacheRead = 100_000 }));
        Assert.Equal(300_000 * 4m / 1_000_000 + 1000 * 15m / 1_000_000, Book.Cost(ProviderKind.OpenAI, "gpt-6.2-sol", new() { Input = 300_000, Output = 1000 }));
    }

    [Fact]
    public void Speed_region_and_searches_change_the_price()
    {
        Assert.Equal(8.8m, Book.Cost(ProviderKind.Anthropic, "claude-opus-5-6", new() { Input = 1_000_000, RateFactor = PriceRules.AnthropicFactor("fast", "us") }));
        Assert.Equal(0.03m, Book.Cost(ProviderKind.Anthropic, "claude-opus-5-6", new() { WebSearches = 3 }));
        Assert.Equal(2.5m, PriceRules.OpenAiFactor("gpt-5.5", "priority"));
        Assert.Equal(1m, PriceRules.OpenAiFactor("gpt-6.2-sol", "default"));
    }

    [Fact]
    public void Seed_has_no_duplicates_and_flags_what_nobody_confirmed()
    {
        var seed = PriceSeed.Defaults;
        Assert.Equal(seed.Count, seed.Select(p => (p.Provider, p.ModelPattern)).Distinct().Count());
        Assert.All(seed, p => Assert.Equal(p.Provider == ProviderKind.Anthropic, p.Confirmed));
        Assert.All(seed, p => Assert.True(p is { InputPerM: > 0, OutputPerM: > 0, CacheReadPerM: > 0, CacheWritePerM: > 0, CacheWrite1hPerM: > 0 }));
    }

    [Fact]
    public void Display_names() => Assert.Equal("Claude Opus 5.6", ModelCatalog.DisplayName("claude-opus-5-6"));
}
