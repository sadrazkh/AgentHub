using System.Text;
using System.Text.Json;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Pricing;

namespace AgentHub.Web.Gateway;

/// <param name="Model">Null = the model that was asked for.</param>
internal sealed record UsagePart(string? Model, TokenUsage Usage);

/// <summary>Reads token counts out of a provider's JSON messages. One instance per response.</summary>
internal abstract class UsageParser(long requestTextBytes)
{
    private const int BytesPerToken = 4; // rough, only for replies that broke off
    private long _textBytes, _thinkingBytes, _sealedBytes;

    /// <summary>The provider reported its final numbers.</summary>
    public bool Complete { get; protected set; }
    /// <summary>Something billed was estimated although the reply came to its end.</summary>
    public bool Guessed { get; protected set; }
    /// <summary>An error arrived inside a 200 stream.</summary>
    public bool Failed { get; protected set; }
    protected bool UsageSeen { get; set; }

    /// <param name="imageModel">Model of OpenAI's image tool, when the request offers it.</param>
    public static UsageParser For(ProviderKind provider, string model, string upstreamModel, long requestTextBytes, DateTime nowUtc, string? imageModel = null) => provider switch
    {
        ProviderKind.Anthropic => new AnthropicParser(upstreamModel, requestTextBytes),
        ProviderKind.OpenAI => new OpenAiParser(model, requestTextBytes, nowUtc, imageModel ?? RequestInfo.DefaultImageModel),
        _ => new GeminiParser(requestTextBytes),
    };

    public abstract void OnMessage(JsonElement root);
    /// <summary>The body ended normally.</summary>
    public virtual void OnEnd() { }
    public abstract List<UsagePart> Result();

    public void AddUnreadOutput(long bytes) => _textBytes += bytes;

    protected void AddText(JsonElement parent, string name) => _textBytes += Bytes(parent, name);
    protected void AddThinking(JsonElement parent, string name) => _thinkingBytes += Bytes(parent, name);
    /// <summary>Reasoning the provider hands out only encrypted, in base64. Its size tells roughly how much there was.</summary>
    protected void AddSealed(JsonElement parent, string name) => _sealedBytes += Bytes(parent, name) * 3 / 4;

    private static long Bytes(JsonElement parent, string name) => Text(parent, name) is { } text ? Encoding.UTF8.GetByteCount(text) : 0;

    /// <summary>Fills the gaps when the reply broke off before the final numbers.</summary>
    protected TokenUsage Final(TokenUsage u)
    {
        if (Complete) return u;
        // Readable thinking and its encrypted form are the same tokens.
        var bytes = _textBytes + Math.Max(_thinkingBytes, _sealedBytes);
        var output = Math.Max(u.Output, (bytes + BytesPerToken - 1) / BytesPerToken);
        return UsageSeen ? u with { Output = output } : u with { Input = requestTextBytes / BytesPerToken, Output = output };
    }

    protected static long? Number(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? Math.Max(0, n) : null;

    protected static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    protected static JsonElement Child(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) ? v : default;

    protected static IEnumerable<JsonElement> Items(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : Enumerable.Empty<JsonElement>();
}

/// <summary>message_start carries the input side, message_delta running totals; the last value of each field counts.</summary>
internal sealed class AnthropicParser(string upstreamModel, long requestTextBytes) : UsageParser(requestTextBytes)
{
    private long _input, _output, _read, _write, _writeLong, _searches;
    private string? _speed, _geo;
    private readonly List<(string Type, string? Model, long Input, long Output, long Read, long Write, long? WriteLong)> _iterations = [];

    public override void OnMessage(JsonElement root)
    {
        switch (Text(root, "type"))
        {
            case "message_start":
                Merge(Child(Child(root, "message"), "usage"));
                break;
            case "content_block_start":
                AddSealed(Child(root, "content_block"), "data"); // redacted_thinking
                break;
            case "content_block_delta":
                var delta = Child(root, "delta");
                AddText(delta, "text");
                AddThinking(delta, "thinking");
                AddSealed(delta, "signature");
                AddText(delta, "partial_json");
                break;
            case "message_delta":
                Merge(Child(root, "usage"));
                if (Number(Child(root, "usage"), "output_tokens") is not null) Complete = true;
                break;
            case "message":
                Merge(Child(root, "usage"));
                Complete = UsageSeen;
                break;
            case "error":
                Failed = true;
                break;
        }
    }

    private void Merge(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object) return;
        UsageSeen = true;
        _input = Number(usage, "input_tokens") ?? _input;
        _output = Number(usage, "output_tokens") ?? _output;
        _read = Number(usage, "cache_read_input_tokens") ?? _read;
        _write = Number(usage, "cache_creation_input_tokens") ?? _write;
        _writeLong = Number(Child(usage, "cache_creation"), "ephemeral_1h_input_tokens") ?? _writeLong;
        _searches = Number(Child(usage, "server_tool_use"), "web_search_requests") ?? _searches;
        _speed = Text(usage, "speed") ?? _speed;
        _geo = Text(usage, "inference_geo") ?? _geo;

        if (Child(usage, "iterations") is not { ValueKind: JsonValueKind.Array } iterations) return;
        _iterations.Clear();
        foreach (var i in iterations.EnumerateArray())
            _iterations.Add((Text(i, "type") ?? "", Text(i, "model"), Number(i, "input_tokens") ?? 0, Number(i, "output_tokens") ?? 0,
                Number(i, "cache_read_input_tokens") ?? 0, Number(i, "cache_creation_input_tokens") ?? 0,
                Number(Child(i, "cache_creation"), "ephemeral_1h_input_tokens")));
    }

    /// <summary>
    /// The top-level numbers leave out compaction, advisor and declined attempts, which are billed too and
    /// possibly on another model. usage.iterations lists every billed pass, so it is used when present.
    /// </summary>
    public override List<UsagePart> Result()
    {
        var factor = PriceRules.AnthropicFactor(_speed, _geo);
        var top = new TokenUsage
        {
            Input = _input, Output = _output, CacheRead = _read, CacheWrite = _write, CacheWriteLong = Math.Min(_writeLong, _write),
            RateFactor = factor, WebSearches = _searches,
        };
        if (_iterations.Count == 0) return [new(null, Final(top))];

        // Iterations may give only the total written; then the top-level share of long writes applies.
        var longShare = _write > 0 ? (decimal)top.CacheWriteLong / _write : 0;
        var parts = new List<UsagePart>();
        foreach (var i in _iterations)
        {
            var other = i.Model is not null && !ModelPattern.SameModel(i.Model, upstreamModel);
            parts.Add(new(other ? i.Model : null, new TokenUsage
            {
                Input = i.Input, Output = i.Output, CacheRead = i.Read, CacheWrite = i.Write,
                CacheWriteLong = Math.Min(i.Write, i.WriteLong ?? (other ? 0 : (long)(i.Write * longShare))),
                RateFactor = other ? PriceRules.AnthropicFactor(null, _geo) : factor,
                WebSearches = parts.Count == 0 ? _searches : 0,
            }));
        }
        return parts;
    }
}

/// <summary>Responses and Chat Completions. Cached and cache-written tokens are part of the input count.</summary>
internal sealed class OpenAiParser(string model, long requestTextBytes, DateTime nowUtc, string imageModel) : UsageParser(requestTextBytes)
{
    private TokenUsage _usage = new();
    private string? _tier;
    private bool _finished;
    private long _webSearches, _fileSearches, _images;
    private long? _billedSearches;
    private TokenUsage? _imageUsage;
    private readonly List<UsagePart> _drawings = [];

    /// <summary>For an image without a token count: the most one costs at 1024x1024 (OpenAI's image guide, December 2026).</summary>
    private const int TokensPerImage = 7024;

    public override void OnMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        var type = Text(root, "type");
        if (type is not null && type.StartsWith("response.", StringComparison.Ordinal))
        {
            if (type.StartsWith("response.reasoning", StringComparison.Ordinal)) AddThinking(root, "delta");
            else AddText(root, "delta");
            var response = Child(root, "response");
            _tier = Text(response, "service_tier") ?? _tier;
            Take(Child(response, "usage"));
            if (type is "response.output_item.done")
            {
                CountTool(Child(root, "item"));
                AddSealed(Child(root, "item"), "encrypted_content");
            }
            if (type is "response.completed" or "response.incomplete" or "response.failed" or "response.done")
            {
                Complete = UsageSeen;
                TakeTools(response);
            }
            if (type is "response.failed") Failed = true;
            return;
        }
        if (type == "error" || root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) Failed = true;

        _tier = Text(root, "service_tier") ?? _tier;
        foreach (var choice in Items(Child(root, "choices")))
        {
            var delta = Child(choice, "delta");
            AddText(delta, "content");
            AddThinking(delta, "reasoning_content");
            AddText(delta, "refusal");
            foreach (var call in Items(Child(delta, "tool_calls"))) AddText(Child(call, "function"), "arguments");
            if (Text(choice, "finish_reason") is not null) _finished = true;
        }
        Take(Child(root, "usage"));
        TakeTools(root);
        // Some services repeat running totals in every chunk, so usage alone does not mean the end.
        if (UsageSeen && (_finished || Text(root, "object") != "chat.completion.chunk")) Complete = true;
    }

    public override void OnEnd() => Complete |= UsageSeen;

    private void Take(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object) return;
        var input = Number(usage, "input_tokens") ?? Number(usage, "prompt_tokens");
        var output = Number(usage, "output_tokens") ?? Number(usage, "completion_tokens");
        if (input is null && output is null) return;
        var details = Child(usage, "input_tokens_details");
        if (details.ValueKind != JsonValueKind.Object) details = Child(usage, "prompt_tokens_details");

        var total = input ?? 0;
        var cached = Math.Min(Number(details, "cached_tokens") ?? 0, total);
        var written = Math.Min(Number(details, "cache_write_tokens") ?? 0, total - cached);
        var writtenLong = Math.Min(Number(Child(details, "cache_write_tokens_details"), "ttl_12h_tokens") ?? 0, written);
        _usage = new() { Input = total - cached - written, Output = output ?? 0, CacheRead = cached, CacheWrite = written, CacheWriteLong = writtenLong };
        UsageSeen = true;
    }

    /// <summary>
    /// The finished response repeats the items of the stream, so its list replaces what was counted on the way.
    /// tool_usage is the provider's own count of billable searches and wins; it may be missing.
    /// </summary>
    private void TakeTools(JsonElement response)
    {
        var images = Child(Child(response, "tool_usage"), "image_gen");
        if (Number(images, "output_tokens") is { } drawn)
        {
            var input = Number(images, "input_tokens") ?? 0;
            var cached = Math.Min(Number(images, "cached_tokens") ?? 0, input);
            _imageUsage = new() { Input = input - cached, CacheRead = cached, Output = drawn };
        }
        _billedSearches = Number(Child(Child(response, "tool_usage"), "web_search"), "num_requests") ?? _billedSearches;
        if (Child(response, "output") is not { ValueKind: JsonValueKind.Array } output || output.GetArrayLength() == 0) return;
        (_webSearches, _fileSearches, _images) = (0, 0, 0);
        _drawings.Clear();
        foreach (var item in output.EnumerateArray()) CountTool(item);
    }

    /// <summary>Opening a page and searching inside it are web_search_call items too, but free.</summary>
    private void CountTool(JsonElement item)
    {
        if (Text(item, "status") != "completed") return;
        var type = Text(item, "type");
        if (type == "web_search_call" && Text(Child(item, "action"), "type") == "search") _webSearches++;
        if (type == "file_search_call") _fileSearches++;
        if (type != "image_generation_call") return;
        _images++;
        // An SVG is written by a text model, which may be another one than the caller asked for.
        var svg = Child(item, "svg_usage");
        if (Text(svg, "model") is { } author)
            _drawings.Add(new(author, new() { Input = Number(svg, "input_tokens") ?? 0, Output = Number(svg, "output_tokens") ?? 0 }));
    }

    public override List<UsagePart> Result()
    {
        var parts = new List<UsagePart>
        {
            new(null, Final(_usage) with
            {
                RateFactor = PriceRules.OpenAiFactor(model, _tier, nowUtc), WebSearches = _billedSearches ?? _webSearches, FileSearches = _fileSearches,
            }),
        };
        parts.AddRange(_drawings);
        // Calls without a record may be missing from the provider's sum, so images next to a zero are estimated too.
        if (_imageUsage is { Total: > 0 }) parts.Add(new(imageModel, _imageUsage));
        else if (_images > 0)
        {
            Guessed = true;
            parts.Add(new(imageModel, new() { Output = _images * TokensPerImage }));
        }
        return parts;
    }
}

/// <summary>Every chunk repeats the totals so far. Cached tokens are part of the prompt; thoughts are billed as output.</summary>
internal sealed class GeminiParser(long requestTextBytes) : UsageParser(requestTextBytes)
{
    private TokenUsage _usage = new();
    private string? _tier;
    private bool _finished;

    public override void OnMessage(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) // streamGenerateContent without alt=sse
        {
            foreach (var item in root.EnumerateArray()) OnMessage(item);
            return;
        }
        foreach (var candidate in Items(Child(root, "candidates")))
        {
            foreach (var part in Items(Child(Child(candidate, "content"), "parts")))
            {
                if (Child(part, "thought").ValueKind == JsonValueKind.True) AddThinking(part, "text");
                else AddText(part, "text");
                AddSealed(part, "thoughtSignature");
            }
            if (Text(candidate, "finishReason") is not null) _finished = true;
        }
        if (Child(root, "error").ValueKind == JsonValueKind.Object) Failed = true;
        var u = Child(root, "usageMetadata");
        if (u.ValueKind == JsonValueKind.Object)
        {
            _tier = Text(u, "serviceTier") ?? _tier;
            var prompt = (Number(u, "promptTokenCount") ?? 0) + (Number(u, "toolUsePromptTokenCount") ?? 0);
            var cached = Math.Min(Number(u, "cachedContentTokenCount") ?? 0, prompt);
            _usage = new()
            {
                Input = prompt - cached, CacheRead = cached,
                Output = (Number(u, "candidatesTokenCount") ?? 0) + (Number(u, "thoughtsTokenCount") ?? 0),
            };
            UsageSeen = true;
        }
        if (_finished && UsageSeen) Complete = true;
    }

    public override void OnEnd() => Complete |= UsageSeen;

    public override List<UsagePart> Result() => [new(null, Final(_usage) with { RateFactor = PriceRules.GeminiFactor(_tier) })];
}
