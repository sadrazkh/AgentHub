using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentHub.Core.Data;
using AgentHub.Core.Pricing;
using AgentHub.Web.Gateway;

namespace AgentHub.Tests.Gateway;

public class ParserTests
{
    private static (List<UsagePart> Parts, UsageParser Parser) Run(ProviderKind provider, string body, bool sse, int piece = int.MaxValue, bool clean = true, long requestBytes = 0, string model = "m")
    {
        var parser = UsageParser.For(provider, model, model, requestBytes, new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc));
        using var meter = new ResponseMeter(parser, sse);
        var bytes = Encoding.UTF8.GetBytes(body);
        for (var i = 0; i < bytes.Length; i += piece)
        {
            meter.Feed(bytes.AsSpan(i, Math.Min(piece, bytes.Length - i)));
            if (piece >= bytes.Length) break;
        }
        meter.Finish(clean);
        return (parser.Result(), parser);
    }

    internal const string AnthropicStream =
        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg\",\"usage\":{\"input_tokens\":10,\"cache_read_input_tokens\":200,\"cache_creation_input_tokens\":50,\"cache_creation\":{\"ephemeral_5m_input_tokens\":20,\"ephemeral_1h_input_tokens\":30},\"output_tokens\":1}}}\n\n" +
        "event: ping\ndata: {\"type\":\"ping\"}\n\n" +
        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"سلام دنیا\"}}\n\n" +
        "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":null},\"usage\":{\"output_tokens\":7}}\n\n" +
        "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":42}}\n\n" +
        "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(int.MaxValue)]
    public void Anthropic_stream_at_any_chunk_size(int piece)
    {
        foreach (var text in new[] { AnthropicStream, AnthropicStream.Replace("\n", "\r\n") })
        {
            var (parts, parser) = Run(ProviderKind.Anthropic, text, true, piece);
            Assert.True(parser.Complete);
            // Running totals: the last message_delta counts, not the sum.
            Assert.Equal(new TokenUsage { Input = 10, Output = 42, CacheRead = 200, CacheWrite = 50, CacheWriteLong = 30 }, Assert.Single(parts).Usage);
        }
    }

    [Fact]
    public void Anthropic_plain_json()
    {
        var (parts, _) = Run(ProviderKind.Anthropic, """{"type":"message","content":[],"usage":{"input_tokens":5,"output_tokens":6,"cache_creation_input_tokens":null,"speed":"fast","server_tool_use":{"web_search_requests":2}}}""", false, 9);
        Assert.Equal(new TokenUsage { Input = 5, Output = 6, RateFactor = 2, WebSearches = 2 }, Assert.Single(parts).Usage);
    }

    [Fact]
    public void Anthropic_iterations_add_compaction_and_split_off_other_models()
    {
        var (parts, _) = Run(ProviderKind.Anthropic, """
            {"type":"message","usage":{"input_tokens":30,"output_tokens":3,"iterations":[
              {"type":"compaction","input_tokens":1000,"output_tokens":50},
              {"type":"message","model":"claude-sonnet-5-20260101","input_tokens":30,"output_tokens":3},
              {"type":"advisor_message","model":"claude-opus-5-6","input_tokens":800,"output_tokens":600}]}}
            """, false, model: "claude-sonnet-5");
        Assert.Equal([null, null, "claude-opus-5-6"], parts.Select(p => p.Model));
        Assert.Equal(1030, parts.Where(p => p.Model is null).Sum(p => p.Usage.Input));
        Assert.Equal(600, parts[2].Usage.Output);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void OpenAi_responses_stream_subtracts_cached_input(int piece)
    {
        const string stream =
            "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"usage\":null}}\n\n" +
            "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"hi\"}\n\n" +
            "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"service_tier\":\"default\",\"usage\":{\"input_tokens\":12000,\"input_tokens_details\":{\"cached_tokens\":4000,\"cache_write_tokens\":7000,\"cache_write_tokens_details\":{\"ttl_30m_tokens\":3000,\"ttl_12h_tokens\":4000}},\"output_tokens\":90,\"output_tokens_details\":{\"reasoning_tokens\":64}}}}\n\n";
        var (parts, parser) = Run(ProviderKind.OpenAI, stream, true, piece);
        Assert.True(parser.Complete);
        Assert.Equal(new TokenUsage { Input = 1000, CacheRead = 4000, CacheWrite = 7000, CacheWriteLong = 4000, Output = 90 }, Assert.Single(parts).Usage);
    }

    private const string OpenAiSearchItems =
        """{"type":"web_search_call","status":"completed","action":{"type":"search","queries":["a","b"]}},""" +
        """{"type":"web_search_call","status":"completed","action":{"type":"open_page","url":"https://x"}},""" +
        """{"type":"web_search_call","status":"failed","action":{"type":"search"}},""" +
        """{"type":"file_search_call","status":"completed","queries":["a"]}""";

    [Fact]
    public void OpenAi_searches_are_counted_once()
    {
        const string usage = "\"usage\":{\"input_tokens\":1,\"output_tokens\":1}";
        var done = string.Concat(JsonDocument.Parse($"[{OpenAiSearchItems}]").RootElement.EnumerateArray()
            .Select(i => $"data: {{\"type\":\"response.output_item.done\",\"item\":{i.GetRawText()}}}\n\n"));
        string End(string more) => $"data: {{\"type\":\"response.completed\",\"response\":{{{more}{usage}}}}}\n\n";
        (long, long) Count(string body, bool sse, bool clean = true)
        {
            var u = Assert.Single(Run(ProviderKind.OpenAI, body, sse, clean: clean).Parts).Usage;
            return (u.WebSearches, u.FileSearches);
        }

        Assert.Equal((1, 1), Count(done + End($"\"output\":[{OpenAiSearchItems}],"), true));
        Assert.Equal((1, 1), Count(done + End("\"output\":[],"), true)); // some services leave the list empty at the end
        Assert.Equal((1, 1), Count(done, true, clean: false));
        Assert.Equal((1, 1), Count($"{{\"object\":\"response\",\"output\":[{OpenAiSearchItems}],{usage}}}", false));
        // The provider's own count of billable searches wins, also when it is zero.
        Assert.Equal((0, 1), Count(done + End("\"tool_usage\":{\"web_search\":{\"num_requests\":0}},"), true));
        Assert.Equal((4, 1), Count($"{{\"object\":\"response\",\"output\":[{OpenAiSearchItems}],\"tool_usage\":{{\"web_search\":{{\"num_requests\":4}}}},{usage}}}", false));
    }

    [Fact]
    public void A_cut_reply_counts_sealed_reasoning_once()
    {
        long Output(ProviderKind provider, params string[] events) =>
            Assert.Single(Run(provider, string.Concat(events.Select(e => $"data: {e}\n\n")), true, clean: false).Parts).Usage.Output;
        var sealed_ = new string('x', 1600); // 1200 bytes, 300 tokens

        Assert.Equal(301, Output(ProviderKind.Anthropic, $$$"""{"type":"content_block_delta","delta":{"type":"signature_delta","signature":"{{{sealed_}}}"}}""", """{"type":"content_block_delta","delta":{"text":"abcd"}}"""));
        Assert.Equal(300, Output(ProviderKind.Anthropic, $$$"""{"type":"content_block_start","content_block":{"type":"redacted_thinking","data":"{{{sealed_}}}"}}"""));
        // The readable text of the same thinking does not add to it.
        Assert.Equal(300, Output(ProviderKind.Anthropic, $$$"""{"type":"content_block_delta","delta":{"thinking":"some words"}}""", $$$"""{"type":"content_block_delta","delta":{"signature":"{{{sealed_}}}"}}"""));
        Assert.Equal(300, Output(ProviderKind.OpenAI, """{"type":"response.reasoning_summary_text.delta","delta":"some words"}""", $$$"""{"type":"response.output_item.done","item":{"encrypted_content":"{{{sealed_}}}"}}"""));
        Assert.Equal(301, Output(ProviderKind.Gemini, $$$"""{"candidates":[{"content":{"parts":[{"text":"abcd","thoughtSignature":"{{{sealed_}}}"}]}}]}"""));
    }

    [Fact]
    public void OpenAi_images_without_a_token_count_are_estimated()
    {
        var (parts, parser) = Run(ProviderKind.OpenAI, """
            {"object":"response","usage":{"input_tokens":1,"output_tokens":1},"output":[{"type":"image_generation_call","status":"completed"},
             {"type":"image_generation_call","status":"completed","svg_usage":{"model":"gpt-6.2-astra","input_tokens":5,"output_tokens":6}},{"type":"image_generation_call","status":"failed"}]}
            """, false);
        Assert.True(parser is { Complete: true, Guessed: true });
        Assert.Equal([("gpt-6.2-astra", 6), (RequestInfo.DefaultImageModel, 2 * 7024)], parts.Skip(1).Select(p => (p.Model!, (int)p.Usage.Output)));
    }

    [Fact]
    public void Gemini_service_tier_scales_the_price()
    {
        var (parts, _) = Run(ProviderKind.Gemini, """{"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":1,"serviceTier":"priority"}}""", false);
        Assert.Equal(new TokenUsage { Input = 10, Output = 1, RateFactor = 1.8m }, Assert.Single(parts).Usage);
    }

    [Fact]
    public void OpenAi_chat_stream_and_json()
    {
        const string stream =
            "data: {\"object\":\"chat.completion.chunk\",\"choices\":[{\"delta\":{\"content\":\"hi\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"object\":\"chat.completion.chunk\",\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"object\":\"chat.completion.chunk\",\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":20,\"prompt_tokens_details\":{\"cached_tokens\":80}}}\n\ndata: [DONE]\n\n";
        var expected = new TokenUsage { Input = 20, CacheRead = 80, Output = 20 };
        var (parts, parser) = Run(ProviderKind.OpenAI, stream, true, 5);
        Assert.True(parser.Complete);
        Assert.Equal(expected, Assert.Single(parts).Usage);
        (parts, _) = Run(ProviderKind.OpenAI, """{"object":"chat.completion","choices":[],"usage":{"prompt_tokens":100,"completion_tokens":20,"prompt_tokens_details":{"cached_tokens":80}}}""", false);
        Assert.Equal(expected, Assert.Single(parts).Usage);
    }

    [Fact]
    public void Gemini_counts_thoughts_as_output_and_cached_inside_prompt()
    {
        const string one = """{"candidates":[{"content":{"parts":[{"text":"a"}]}}],"usageMetadata":{"promptTokenCount":100,"candidatesTokenCount":1}}""";
        const string two = """{"candidates":[{"content":{"parts":[{"text":"b"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":100,"toolUsePromptTokenCount":5,"cachedContentTokenCount":60,"candidatesTokenCount":10,"thoughtsTokenCount":30,"totalTokenCount":145}}""";
        var expected = new TokenUsage { Input = 45, CacheRead = 60, Output = 40 };
        Assert.Equal(expected, Assert.Single(Run(ProviderKind.Gemini, $"data: {one}\r\n\r\ndata: {two}\r\n\r\n", true, 3).Parts).Usage);
        Assert.Equal(expected, Assert.Single(Run(ProviderKind.Gemini, $"[{one},\n{two}]", false, 3).Parts).Usage);
        Assert.Equal(expected, Assert.Single(Run(ProviderKind.Gemini, two, false).Parts).Usage);
    }

    [Fact]
    public void A_reply_cut_short_is_estimated_from_its_text()
    {
        var cut = AnthropicStream[..AnthropicStream.IndexOf("event: message_delta", StringComparison.Ordinal)];
        var (parts, parser) = Run(ProviderKind.Anthropic, cut, true, clean: false);
        Assert.False(parser.Complete);
        var u = Assert.Single(parts).Usage;
        Assert.Equal((10, 200, 50), (u.Input, u.CacheRead, u.CacheWrite)); // known from message_start
        Assert.Equal((Encoding.UTF8.GetByteCount("سلام دنیا") + 3) / 4, u.Output);

        // OpenAI says nothing about input before the end, so that is estimated too.
        (parts, parser) = Run(ProviderKind.OpenAI, "data: {\"type\":\"response.output_text.delta\",\"delta\":\"12345678\"}\n\n", true, clean: false, requestBytes: 400);
        Assert.False(parser.Complete);
        Assert.Equal((100, 2), (parts[0].Usage.Input, parts[0].Usage.Output));
    }

    [Fact]
    public void Broken_json_never_throws()
    {
        var (parts, parser) = Run(ProviderKind.Anthropic, "data: {oops\n\ndata: [1,2]\n\ndata: \"x\"\n\n", true);
        Assert.False(parser.Complete);
        Assert.Single(parts);
        Run(ProviderKind.OpenAI, "data: 5\n\ndata: {\"usage\":[]}\n\n", true);
        Run(ProviderKind.Gemini, "<html>", false);
    }
}

public class RequestInfoTests
{
    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(byte[] bytes) => Memory = bytes;
        public Segment Add(byte[] bytes)
        {
            var next = new Segment(bytes) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    /// <summary>Bodies arrive in blocks, so a name or a value can lie across two of them.</summary>
    private static ReadOnlySequence<byte> Blocks(string json, int size)
    {
        var blocks = Encoding.UTF8.GetBytes(json).Chunk(size).ToList();
        if (blocks.Count == 0) return default;
        var first = new Segment(blocks[0]);
        var last = blocks.Skip(1).Aggregate(first, (s, b) => s.Add(b));
        return new(first, 0, last, last.Memory.Length);
    }

    private static RequestInfo Read(string json, ProviderKind provider = ProviderKind.OpenAI, int size = 3) => RequestInfo.Read(Blocks(json, size), provider);

    private static string Rewrite(string json, string? model = null, bool usage = false)
    {
        string One(int size)
        {
            var body = Blocks(json, size);
            var parts = RequestInfo.Read(body, ProviderKind.OpenAI).Rewrite(body, model, usage);
            return parts is null ? json : Encoding.UTF8.GetString(parts.SelectMany(p => p.ToArray()).ToArray());
        }
        var whole = One(int.MaxValue);
        foreach (var size in new[] { 1, 7 }) Assert.Equal(whole, One(size));
        return whole;
    }

    [Fact]
    public void Finds_the_top_level_model_only()
    {
        var info = Read("""{"messages":[{"model":"no"}],"metadata":{"model":"no"},"mod\u0065l":"yes","stream":true}""");
        Assert.Equal(("yes", true), (info.Model, info.Stream));
    }

    [Theory]
    [InlineData("""{"model":"a","model":"b"}""")]
    [InlineData("""{"model":5}""")]
    [InlineData("""["model"]""")]
    [InlineData("""{"model":"a"} x""")]
    [InlineData("")]
    public void Refuses_ambiguous_or_broken_bodies(string json) =>
        Assert.ThrowsAny<JsonException>(() => Read(json));

    [Fact]
    public void Collects_models_that_can_be_billed_on_the_side()
    {
        var info = Read("""{"model":"a","tools":[{"name":"x","input_schema":{"model":"no"}},{"type":"advisor_20260301","model":"b"}],"fallbacks":[{"model":"c"}]}""", ProviderKind.Anthropic);
        Assert.Equal(["b", "c"], info.ExtraModels);

        // A tool call of the client's own is not a tool of the provider's.
        Assert.Empty(Read("""{"model":"a","messages":[{"content":[{"type":"tool_use","input":{"model":"no","tools":[{"model":"no"}]}}]}]}""", ProviderKind.Anthropic).ExtraModels);
        Assert.Empty(Read("""{"model":"a","tools":[{"type":"function","parameters":{"properties":{"model":{"type":"string"}},"default":{"model":"no"}}}],"tool_choice":{"type":"image_generation"}}""").ExtraModels);

        info = Read("""{"tools":[{"type":"namespace","tools":[{"type":"image_generation"}]},{"type":"function","parameters":{}},{"model":"d"}],"model":"a","input":[{"tools":[{"model":"e"}]}]}""");
        Assert.Equal([RequestInfo.DefaultImageModel, "d", "e"], info.ExtraModels);
        Assert.Equal((RequestInfo.DefaultImageModel, "a"), (info.ImageModel, info.Model));
    }

    [Fact]
    public void Side_models_are_limited_in_number_and_length()
    {
        var many = string.Join(',', Enumerable.Range(0, 17).Select(i => $$"""{"model":"m{{i}}"}"""));
        Assert.ThrowsAny<JsonException>(() => Read($$"""{"model":"a","tools":[{{many}}]}""", size: 4096));
        Assert.ThrowsAny<JsonException>(() => Read($$"""{"model":"{{new string('a', 2000)}}"}""", size: 4096));
    }

    [Fact]
    public void Model_map_changes_nothing_but_the_name() =>
        Assert.Equal("""{ "x" : 1.0, "model" : "new" , "y":"é\u00e9"}""", Rewrite("""{ "x" : 1.0, "model" : "old" , "y":"é\u00e9"}""", "new"));

    [Theory]
    [InlineData("""{"model":"a"}""", """{"stream_options":{"include_usage":true},"model":"a"}""")]
    [InlineData("""{"model":"a","stream_options":{ }}""", """{"model":"a","stream_options":{"include_usage":true }}""")]
    [InlineData("""{"stream_options":{"o":{"k":1}},"model":"a"}""", """{"stream_options":{"include_usage":true,"o":{"k":1}},"model":"a"}""")]
    [InlineData("""{"model":"a","stream_options":null}""", """{"model":"a","stream_options":{"include_usage":true}}""")]
    [InlineData("""{"model":"a","stream_options":{"include_usage":false}}""", """{"model":"a","stream_options":{"include_usage":true}}""")]
    [InlineData("""{"stream_options":{"o":1,"include_usage": null },"model":"a"}""", """{"stream_options":{"o":1,"include_usage": true },"model":"a"}""")]
    [InlineData("""{"model":"a","stream_options":{"include_usage":true}}""", """{"model":"a","stream_options":{"include_usage":true}}""")]
    public void Usage_flag_is_always_on(string before, string after)
    {
        Assert.Equal(after, Rewrite(before, usage: true));
        JsonDocument.Parse(after).Dispose();
    }
}
