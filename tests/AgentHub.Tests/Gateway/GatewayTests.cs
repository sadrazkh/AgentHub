using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AgentHub.Tests.Gateway;

public class GatewayTests
{
    private const string Messages = "/gw/anthropic/v1/messages?beta=true", Body = """{"model":"claude-opus-5-6","stream":true,"messages":[]}""";
    private const string Reply = """{"type":"message","content":[],"usage":{"input_tokens":1000,"output_tokens":100}}""";

    private static JsonElement Error(string body) => JsonDocument.Parse(body).RootElement.GetProperty("error");

    // ---- pass-through ----

    [Fact]
    public async Task Stream_passes_byte_for_byte_and_is_counted()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Sse(ParserTests.AnthropicStream, 11));
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Messages, Body, ("x-api-key", hub.Key), ("Authorization", "Bearer " + hub.Key),
            ("anthropic-version", "2023-06-01"), ("anthropic-beta", "a-1,new-thing-2099"), ("anthropic-brand-new", "x"), ("x-claude-code-session-id", "s1"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("text/event-stream", r.Content.Headers.ContentType!.MediaType);
        Assert.Equal(ParserTests.AnthropicStream, await r.Content.ReadAsStringAsync());

        var seen = Assert.Single(up.Requests);
        Assert.Equal("/v1/messages?beta=true", seen.PathAndQuery);
        Assert.Equal(Body, seen.Text);
        Assert.Equal(Hub.AnthropicKey, seen.Header("x-api-key"));
        Assert.Equal(("2023-06-01", "a-1,new-thing-2099", "x", "s1", "identity"),
            (seen.Header("anthropic-version"), seen.Header("anthropic-beta"), seen.Header("anthropic-brand-new"), seen.Header("x-claude-code-session-id"), seen.Header("accept-encoding")));
        Assert.DoesNotContain(seen.Headers, h => h.Value.Contains("ahk_"));

        var u = Assert.Single(await hub.UsageAsync());
        Assert.Equal((10, 42, 200, 50), (u.InputTokens, u.OutputTokens, u.CacheReadTokens, u.CacheWriteTokens));
        // 10 x 4 + 42 x 20 + 200 x 0.2 + 20 x 5 + 30 x 8, per million
        Assert.Equal(0.00126m, u.CostUsd);
        Assert.Equal((1, 1, 1, UsageStatus.Ok, false, true), (u.UserId, u.DeviceId, u.ConnectionId!.Value, u.Status, u.Estimated, u.PriceKnown));
    }

    [Fact]
    public async Task Events_arrive_while_the_upstream_is_still_writing()
    {
        var go = new TaskCompletionSource();
        await using var up = await FakeUpstream.StartAsync(async (ctx, _) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("event: ping\ndata: {\"type\":\"ping\"}\n\n");
            await ctx.Response.Body.FlushAsync();
            await go.Task;
        });
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Messages, Body);
        var buffer = new byte[100];
        var n = await (await r.Content.ReadAsStreamAsync()).ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("event: ping", Encoding.UTF8.GetString(buffer, 0, n));
        Assert.Equal(1, hub.Metrics.InFlight);
        go.SetResult();
    }

    [Fact]
    public async Task Upstream_errors_keep_status_body_and_headers()
    {
        const string error = """{"type":"error","error":{"type":"invalid_request_error","message":"context_management: Extra inputs are not permitted"}}""";
        await using var up = await FakeUpstream.StartAsync((ctx, s) =>
        {
            ctx.Response.Headers["x-should-retry"] = "true";
            ctx.Response.Headers["anthropic-ratelimit-unified-status"] = "allowed";
            ctx.Response.Headers.SetCookie = "a=b";
            return FakeUpstream.Json(error, 400)(ctx, s);
        });
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Messages, Body);
        Assert.Equal((HttpStatusCode.BadRequest, error), (r.StatusCode, await r.Content.ReadAsStringAsync()));
        Assert.Equal(("true", "allowed"), (r.Headers.GetValues("x-should-retry").Single(), r.Headers.GetValues("anthropic-ratelimit-unified-status").Single()));
        Assert.False(r.Headers.Contains("Set-Cookie"));
        var u = Assert.Single(await hub.UsageAsync());
        Assert.Equal((UsageStatus.UpstreamError, 400, 0m, false), (u.Status, u.HttpStatus, u.CostUsd, u.Estimated));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    public async Task Compressed_replies_are_opened_and_counted(string encoding)
    {
        await using var up = await FakeUpstream.StartAsync(async (ctx, _) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.ContentEncoding = encoding;
            await using Stream z = encoding == "gzip" ? new GZipStream(ctx.Response.Body, CompressionLevel.Fastest) : new BrotliStream(ctx.Response.Body, CompressionLevel.Fastest);
            await z.WriteAsync(Encoding.UTF8.GetBytes(ParserTests.AnthropicStream));
        });
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Messages, Body);
        Assert.Empty(r.Content.Headers.ContentEncoding);
        Assert.Equal(ParserTests.AnthropicStream, await r.Content.ReadAsStringAsync());
        Assert.Equal(42, (await hub.UsageAsync()).Single().OutputTokens);
    }

    [Fact]
    public async Task Counting_tokens_is_not_usage()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json("""{"input_tokens":5}"""));
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync("/gw/anthropic/v1/messages/count_tokens", Body);
        Assert.Equal("""{"input_tokens":5}""", await r.Content.ReadAsStringAsync());
        await Task.Delay(600);
        Assert.Empty(await hub.UsageAsync(0));
    }

    [Fact]
    public async Task OpenAi_and_Gemini_reach_their_paths_with_their_own_credentials()
    {
        await using var up = await FakeUpstream.StartAsync((ctx, s) => s.PathAndQuery.StartsWith("/v1beta")
            ? FakeUpstream.Json("""{"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":2,"thoughtsTokenCount":3}}""")(ctx, s)
            : FakeUpstream.Json("""{"object":"response","usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":4},"output_tokens":2}}""")(ctx, s));
        await using var hub = await Hub.StartAsync(up.Url);

        using var a = await hub.SendAsync("/gw/openai/v1/responses", """{"model":"gpt-6.2-sol"}""", ("Authorization", "Bearer " + hub.Key), ("OpenAI-Organization", "mine"));
        using var b = await hub.SendAsync("/gw/gemini/v1beta/models/gemini-4-neon:streamGenerateContent?alt=sse&key=" + hub.Key, """{"contents":[]}""", ("x-goog-api-key", hub.Key));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (a.StatusCode, b.StatusCode));
        var seen = up.Requests.ToArray();
        Assert.Equal(("/v1/responses", "Bearer " + Hub.OpenAiKey, null), (seen[0].PathAndQuery, seen[0].Header("Authorization"), seen[0].Header("OpenAI-Organization")));
        Assert.Equal(("/v1beta/models/gemini-4-neon:streamGenerateContent?alt=sse", Hub.GeminiKey, null), (seen[1].PathAndQuery, seen[1].Header("x-goog-api-key"), seen[1].Header("Authorization")));

        var rows = await hub.UsageAsync(2);
        Assert.Equal((6, 4, 2, "gpt-6.2-sol"), (rows[0].InputTokens, rows[0].CacheReadTokens, rows[0].OutputTokens, rows[0].Model));
        Assert.Equal((10, 5, "gemini-4-neon"), (rows[1].InputTokens, rows[1].OutputTokens, rows[1].Model));
    }

    [Fact]
    public async Task Model_map_and_chat_usage_flag_change_only_that_and_price_uses_the_multiplier()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json("""{"object":"chat.completion","usage":{"prompt_tokens":1000000,"completion_tokens":0}}"""));
        await using var hub = await Hub.StartAsync(up.Url, db =>
        {
            var c = db.Connections.Local.Single(c => c.Id == 2);
            (c.ModelMapJson, c.PriceMultiplier, c.BaseUrl) = ("""{"gpt-6.2-sol":"vendor/sol"}""", 0.5m, up.Url + "/api/v1/");
        });
        using var r = await hub.SendAsync("/gw/openai/v1/chat/completions", """{"model": "gpt-6.2-sol", "stream":true}""");
        var seen = Assert.Single(up.Requests);
        Assert.Equal(("/api/v1/chat/completions", """{"stream_options":{"include_usage":true},"model": "vendor/sol", "stream":true}"""), (seen.PathAndQuery, seen.Text));
        var u = Assert.Single(await hub.UsageAsync());
        Assert.Equal(("gpt-6.2-sol", 2m), (u.Model, u.CostUsd)); // 1M x $2 x 2 (over 272k) x 0.5
    }

    [Fact]
    public async Task An_advisor_on_another_model_gets_its_own_row()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(
            """{"type":"message","usage":{"input_tokens":1,"output_tokens":1,"iterations":[{"type":"message","input_tokens":1,"output_tokens":1},{"type":"advisor_message","model":"claude-opus-5-6","input_tokens":1000000,"output_tokens":0}]}}"""));
        await using var hub = await Hub.StartAsync(up.Url);
        const string body = """{"model":"claude-sonnet-5-6","tools":[{"type":"advisor_20260301","name":"advisor","model":"claude-opus-5-6"}]}""";
        (await hub.SendAsync(Messages, body)).Dispose();
        var rows = await hub.UsageAsync(2);
        Assert.Equal(["claude-sonnet-5-6", "claude-opus-5-6"], rows.Select(u => u.Model));
        Assert.Equal(4m, rows[1].CostUsd);

        // And it cannot be used to reach a blocked model.
        await hub.ChangeAsync(db => db.Limits.Add(new LimitRule { Metric = LimitMetric.Requests, Window = LimitWindow.Day, Amount = 0, ModelPattern = "claude-opus-*" }));
        using var r = await hub.SendAsync(Messages, body);
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    // ---- keys ----

    [Fact]
    public async Task Bad_keys_are_refused_in_each_providers_shape()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url);
        using var a = await hub.SendAsync(Messages, Body, ("x-api-key", "ahk_wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, a.StatusCode);
        Assert.Equal("authentication_error", Error(await a.Content.ReadAsStringAsync()).GetProperty("type").GetString());
        using var b = await hub.SendAsync("/gw/openai/v1/responses", "{}", ("Authorization", "Bearer sk-other"));
        Assert.Equal("invalid_key", Error(await b.Content.ReadAsStringAsync()).GetProperty("code").GetString());
        using var c = await hub.SendAsync("/gw/gemini/v1beta/models/x:generateContent", "{}", ("x", "y"));
        Assert.Equal("UNAUTHENTICATED", Error(await c.Content.ReadAsStringAsync()).GetProperty("status").GetString());

        await hub.ChangeAsync(db => db.Users.Single().IsActive = false);
        using var d = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.Unauthorized, d.StatusCode);
        await hub.ChangeAsync(db => { db.Users.Single().IsActive = true; db.Devices.Single().AllowApiPool = false; });
        using var e = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.Forbidden, e.StatusCode);
        Assert.Empty(up.Requests);
    }

    [Fact]
    public async Task Own_subscription_forwards_the_login_and_strips_the_hub_key()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url);
        const string login = "Bearer sk-ant-oat01-personal";
        using var r = await hub.SendAsync("/gw/sub/anthropic/v1/messages?beta=true", Body, ("Authorization", login), ("X-AgentHub-Key", hub.Key), ("anthropic-beta", "oauth-2025-04-20"), ("Cookie", "ah_session=x"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var seen = Assert.Single(up.Requests);
        Assert.Equal((login, "oauth-2025-04-20", null, null, null), (seen.Header("Authorization"), seen.Header("anthropic-beta"), seen.Header("X-AgentHub-Key"), seen.Header("x-api-key"), seen.Header("Cookie")));

        var u = Assert.Single(await hub.UsageAsync());
        Assert.Equal((AccessMode.OwnSubscription, null, 0.006m), (u.Mode, u.ConnectionId, u.CostUsd)); // list price equivalent

        using var codex = await hub.SendAsync("/gw/sub/codex/responses", """{"model":"gpt-6.2-sol"}""", ("Authorization", "Bearer jwt"), ("X-AgentHub-Key", hub.Key), ("ChatGPT-Account-ID", "acc"));
        Assert.Equal(HttpStatusCode.OK, codex.StatusCode);
        Assert.Equal(("/backend-api/codex/responses", "acc"), (up.Requests.Last().PathAndQuery, up.Requests.Last().Header("ChatGPT-Account-ID")));
    }

    /// <summary>The paths and headers Codex 0.180.0 uses with a ChatGPT login (openai/codex, tag rust-v0.180.0).</summary>
    [Fact]
    public async Task Codex_with_a_chatgpt_login_reaches_every_path_it_needs()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json("""{"models":[]}"""));
        await using var hub = await Hub.StartAsync(up.Url);
        (string, string)[] headers =
        [
            ("Authorization", "Bearer jwt"), ("X-AgentHub-Key", hub.Key), ("ChatGPT-Account-ID", "acc"), ("originator", "codex_exec"), ("session-id", "s"), ("thread-id", "t"),
            ("x-client-request-id", "r"), ("x-codex-turn-metadata", "{\"a\":1}"), ("x-codex-beta-features", "remote_compaction_v2"), ("x-openai-internal-codex-responses-lite", "true"),
        ];
        using var get = hub.Post("/gw/sub/codex/models?client_version=0.180.0", "", headers);
        (get.Method, get.Content) = (HttpMethod.Get, null);
        using var models = await hub.Client.SendAsync(get);
        Assert.Equal((HttpStatusCode.OK, """{"models":[]}"""), (models.StatusCode, await models.Content.ReadAsStringAsync()));
        foreach (var path in new[] { "responses", "responses/compact", "memories/trace_summarize" })
        {
            using var r = await hub.SendAsync("/gw/sub/codex/" + path, """{"model":"gpt-6.2-sol"}""", headers);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        Assert.Equal(["models?client_version=0.180.0", "responses", "responses/compact", "memories/trace_summarize"],
            up.Requests.Select(q => q.PathAndQuery.Replace("/backend-api/codex/", "")));
        Assert.All(up.Requests, q =>
        {
            Assert.All(headers.Where(h => h.Item1 != "X-AgentHub-Key"), h => Assert.Equal(h.Item2, q.Header(h.Item1)));
            Assert.Null(q.Header("X-AgentHub-Key"));
        });
    }

    /// <summary>What code.claude.com/docs/en/llm-gateway-protocol asks of a gateway.</summary>
    [Theory]
    [InlineData("/gw/anthropic")]
    [InlineData("/gw/sub/anthropic")]
    public async Task Claude_code_headers_pass_in_both_directions(string root)
    {
        await using var up = await FakeUpstream.StartAsync((ctx, s) =>
        {
            ctx.Response.Headers["anthropic-ratelimit-unified-status"] = "allowed";
            ctx.Response.Headers["request-id"] = "req_1";
            ctx.Response.Headers["x-should-retry"] = "false";
            return FakeUpstream.Json("""{"type":"error","error":{"type":"invalid_request_error","message":"no"}}""", 400)(ctx, s);
        });
        await using var hub = await Hub.StartAsync(up.Url);
        const string body = """{"model":"claude-opus-5-6","context_management":{"edits":[]},"unknown_field":1}""";
        foreach (var path in new[] { "/v1/messages?beta=true", "/v1/messages/count_tokens?beta=true" })
        {
            using var r = await hub.SendAsync(root + path, body, ("Authorization", root.Contains("sub") ? "Bearer login" : "Bearer " + hub.Key), ("X-AgentHub-Key", hub.Key),
                ("anthropic-version", "2023-06-01"), ("anthropic-beta", "a-2026-01-01,b-2026-01-01"), ("x-claude-code-session-id", "s"));
            Assert.Equal((HttpStatusCode.BadRequest, "no"), (r.StatusCode, Error(await r.Content.ReadAsStringAsync()).GetProperty("message").GetString()));
            Assert.Equal(("allowed", "req_1", "false"), (r.Headers.GetValues("anthropic-ratelimit-unified-status").Single(), r.Headers.GetValues("request-id").Single(), r.Headers.GetValues("x-should-retry").Single()));
            var seen = up.Requests.Last();
            Assert.Equal((path, body, "2023-06-01", "a-2026-01-01,b-2026-01-01", "s"),
                (seen.PathAndQuery, seen.Text, seen.Header("anthropic-version"), seen.Header("anthropic-beta"), seen.Header("x-claude-code-session-id")));
        }
    }

    [Fact]
    public async Task Own_subscription_refuses_a_hub_key_among_the_login_headers()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url);
        foreach (var headers in new (string, string)[][]
        {
            [("Authorization", "Bearer " + hub.Key)],
            [("Authorization", "Bearer " + hub.Key), ("X-AgentHub-Key", hub.Key)],
            [("Authorization", "Bearer login"), ("x-api-key", hub.Key)],
            [("X-AgentHub-Key", hub.Key)],
        })
        {
            using var r = await hub.SendAsync("/gw/sub/anthropic/v1/messages", Body, headers);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        }
        Assert.Empty(up.Requests);
    }

    [Fact]
    public async Task Secrets_never_reach_logs_errors_or_the_database()
    {
        await using var up = await FakeUpstream.StartAsync((ctx, s) => FakeUpstream.Json("{\"error\":{\"message\":\"Incorrect API key provided: " + s.Header("x-api-key") + "\"}}", 401)(ctx, s));
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Messages, Body);
        var text = await r.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode); // not 401: the caller's key is fine
        using var s = await hub.SendAsync("/gw/sub/anthropic/v1/messages", Body, ("Authorization", "Bearer personal-login"), ("X-AgentHub-Key", hub.Key));

        string? lastError = null;
        await Hub.WaitAsync(() => { using var db = hub.Db.CreateDbContext(); return (lastError = db.Connections.Find(1)!.LastError) is not null; });
        foreach (var secret in new[] { Hub.AnthropicKey, hub.Key, "personal-login" })
        {
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain(secret, lastError!);
            Assert.DoesNotContain(secret, hub.Log.All);
        }
    }

    // ---- limits ----

    [Fact]
    public async Task A_reached_limit_answers_429_that_must_not_be_retried()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url, db => db.Limits.Add(new LimitRule { Metric = LimitMetric.Tokens, Window = LimitWindow.Day, Amount = 1100 }));
        using var first = await hub.SendAsync(Messages, Body);
        await first.Content.ReadAsStringAsync();
        await Hub.WaitAsync(() => hub.Services.GetRequiredService<ILimitService>().StatesFor(1).Single().Used == 1100);
        using var r = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode);
        Assert.Equal("false", r.Headers.GetValues("x-should-retry").Single());
        Assert.True(r.Headers.RetryAfter!.Delta > TimeSpan.Zero);
        var e = Error(await r.Content.ReadAsStringAsync());
        Assert.Equal(("rate_limit_error", "limit_reached"), (e.GetProperty("type").GetString(), e.GetProperty("code").GetString()));
        Assert.Contains("1,100 توکن", e.GetProperty("message").GetString());
        Assert.Single(up.Requests);
    }

    [Fact]
    public async Task Blocked_and_unpriced_models_answer_403()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url, db => db.Limits.AddRange(
            new LimitRule { Metric = LimitMetric.Requests, Window = LimitWindow.Day, Amount = 0, ModelPattern = "claude-opus-*" },
            new LimitRule { Metric = LimitMetric.CostUsd, Window = LimitWindow.Day, Amount = 10 }));
        using var a = await hub.SendAsync(Messages, Body);
        Assert.Equal((HttpStatusCode.Forbidden, "model_blocked"), (a.StatusCode, a.Headers.GetValues("x-agenthub-error").Single()));
        using var b = await hub.SendAsync(Messages, """{"model":"claude-next"}""");
        Assert.Equal((HttpStatusCode.Forbidden, "price_unknown"), (b.StatusCode, b.Headers.GetValues("x-agenthub-error").Single()));
        Assert.Empty(up.Requests);
    }

    [Fact]
    public async Task Model_lists_show_what_this_user_can_use()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url, db =>
        {
            db.Connections.Local.Single(c => c.Id == 1).ModelPatterns = "claude-opus-5*, claude-sonnet-5-6";
            db.Limits.Add(new LimitRule { Metric = LimitMetric.Requests, Window = LimitWindow.Day, Amount = 0, ModelPattern = "claude-opus-5" });
        });
        async Task<JsonElement> Get(string path)
        {
            using var m = new HttpRequestMessage(HttpMethod.Get, path);
            m.Headers.Add("x-api-key", hub.Key);
            using var r = await hub.Client.SendAsync(m);
            return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        }
        var anthropic = await Get("/gw/anthropic/v1/models?limit=1000");
        Assert.Equal(["claude-opus-5-6", "claude-opus-5-5", "claude-sonnet-5-6"], anthropic.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString()));
        Assert.Equal("list", (await Get("/gw/openai/v1/models")).GetProperty("object").GetString());
        Assert.Contains("models/gemini-4-neon", (await Get("/gw/gemini/v1beta/models")).GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString()));
        Assert.Equal("Claude Opus 5.6", (await Get("/gw/anthropic/v1/models/claude-opus-5-6")).GetProperty("display_name").GetString());
        Assert.Empty(up.Requests);
    }

    // ---- failover ----

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(529)]
    public async Task Failures_before_the_headers_move_to_the_next_connection(int status)
    {
        await using var bad = await FakeUpstream.StartAsync(FakeUpstream.Json("{}", status, "120"));
        await using var good = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(bad.Url, db => db.Connections.Add(Hub.Connection(9, ProviderKind.Anthropic, good.Url, "second-key", 200)));
        for (var i = 0; i < 2; i++)
        {
            using var r = await hub.SendAsync(Messages, Body);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        Assert.Single(bad.Requests); // the second call skipped it
        Assert.Equal((2, Body, "second-key"), (good.Requests.Count, good.Requests.First().Text, good.Requests.First().Header("x-api-key")));
        Assert.All(await hub.UsageAsync(2), u => Assert.Equal(9, u.ConnectionId));

        // Only a refused key speaks for every model.
        ApiConnection? stored = null;
        await Hub.WaitAsync(() => { using var db = hub.Db.CreateDbContext(); return (stored = db.Connections.Find(1))!.LastError is not null; });
        Assert.Equal((status == 401, status != 401), (stored!.CooldownUntilUtc is not null, stored.LastError!.Contains("claude-opus-5-6")));
        if (status == 429) Assert.Contains("120", stored.LastError);
    }

    [Theory]
    [InlineData(402, "{}")]
    [InlineData(400, """{"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API."}}""")]
    public async Task An_empty_account_hands_over_to_the_next_one(int status, string error)
    {
        await using var empty = await FakeUpstream.StartAsync(FakeUpstream.Json(error, status));
        await using var good = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(empty.Url, db => db.Connections.Add(Hub.Connection(9, ProviderKind.Anthropic, good.Url, "k", 200)));
        for (var i = 0; i < 2; i++)
        {
            using var r = await hub.SendAsync(Messages, Body);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        Assert.Single(empty.Requests);
    }

    [Fact]
    public async Task An_ordinary_bad_request_is_passed_on_and_not_retried()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json("""{"type":"error","error":{"message":"max_tokens"}}""", 400));
        await using var other = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url, db => db.Connections.Add(Hub.Connection(9, ProviderKind.Anthropic, other.Url, "k", 200)));
        using var r = await hub.SendAsync(Messages, Body);
        Assert.Equal((HttpStatusCode.BadRequest, true), (r.StatusCode, (await r.Content.ReadAsStringAsync()).Contains("max_tokens")));
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task An_unreachable_service_also_fails_over()
    {
        await using var good = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync("http://127.0.0.1:1", db => db.Connections.Add(Hub.Connection(9, ProviderKind.Anthropic, good.Url, "k", 200)));
        using var r = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task When_all_connections_cool_down_the_answer_is_503_with_a_wait()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json("""{"type":"error"}""", 429, "90"));
        await using var hub = await Hub.StartAsync(up.Url);
        using var first = await hub.SendAsync(Messages, Body);
        Assert.Equal((HttpStatusCode.TooManyRequests, """{"type":"error"}"""), (first.StatusCode, await first.Content.ReadAsStringAsync()));
        using var second = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.InRange(second.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 80, 90);
        Assert.Single(up.Requests);

        // An admin ends the pause by saving the connection.
        await Hub.WaitAsync(() => { using var db = hub.Db.CreateDbContext(); return db.Connections.Find(1)!.LastErrorUtc is not null; });
        up.Answer = FakeUpstream.Json(Reply);
        await hub.ChangeAsync(db => db.Connections.Find(1)!.LastErrorUtc = null);
        using var third = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
    }

    [Fact]
    public async Task A_break_after_the_headers_is_not_retried_and_not_hidden()
    {
        await using var bad = await FakeUpstream.StartAsync(async (ctx, _) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(ParserTests.AnthropicStream[..ParserTests.AnthropicStream.IndexOf("event: message_delta", StringComparison.Ordinal)]);
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(100);
            ctx.Abort();
        });
        await using var good = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(bad.Url, db => db.Connections.Add(Hub.Connection(9, ProviderKind.Anthropic, good.Url, "k", 200)));
        using var r = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await Assert.ThrowsAnyAsync<Exception>(() => r.Content.ReadAsStringAsync());
        Assert.Empty(good.Requests);
        var u = Assert.Single(await hub.UsageAsync());
        Assert.Equal((UsageStatus.UpstreamError, true, 10, 200), (u.Status, u.Estimated, u.InputTokens, u.CacheReadTokens));
        Assert.True(u.OutputTokens > 0);
    }

    [Fact]
    public async Task Redirects_are_not_followed()
    {
        await using var other = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var up = await FakeUpstream.StartAsync((ctx, _) => { ctx.Response.Redirect(other.Url + "/steal"); return Task.CompletedTask; });
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task Connections_are_chosen_by_model_group_and_steady_affinity()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url, db =>
        {
            db.Groups.Add(new Group { Id = 5, Name = "g" });
            db.Connections.Local.Single(c => c.Id == 1).ModelPatterns = "claude-haiku-*";
            var foreign = Hub.Connection(10, ProviderKind.Anthropic, up.Url, "group-key", 1);
            foreign.GroupId = 5;
            db.Connections.AddRange(foreign, Hub.Connection(11, ProviderKind.Anthropic, up.Url, "key-11"), Hub.Connection(12, ProviderKind.Anthropic, up.Url, "key-12"));
        });
        for (var i = 0; i < 60; i++)
        {
            using var r = await hub.SendAsync(Messages, Body, ("x-api-key", hub.Key), ("x-claude-code-session-id", "s" + i % 20));
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        var bySession = up.Requests.GroupBy(q => q.Header("x-claude-code-session-id")).ToList();
        Assert.All(bySession, g => Assert.Single(g.Select(q => q.Header("x-api-key")).Distinct()));
        Assert.Equal(["key-11", "key-12"], up.Requests.Select(q => q.Header("x-api-key")).Distinct().Order());
    }

    // ---- leaving, waiting, odd input ----

    [Fact]
    public async Task When_the_client_leaves_the_upstream_stops_and_the_use_is_estimated()
    {
        var upstreamStopped = new TaskCompletionSource();
        await using var up = await FakeUpstream.StartAsync(async (ctx, _) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(ParserTests.AnthropicStream[..ParserTests.AnthropicStream.IndexOf("event: message_delta", StringComparison.Ordinal)]);
            await ctx.Response.Body.FlushAsync();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { upstreamStopped.SetResult(); }
        });
        await using var hub = await Hub.StartAsync(up.Url);
        using (var r = await hub.SendAsync(Messages, Body))
            await (await r.Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[300]);
        await upstreamStopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var u = Assert.Single(await hub.UsageAsync());
        Assert.Equal((UsageStatus.Aborted, true, 10), (u.Status, u.Estimated, u.InputTokens));
        await Hub.WaitAsync(() => hub.Metrics.InFlight == 0);
    }

    [Fact]
    public async Task Shutdown_cuts_a_running_reply_and_still_stores_its_use()
    {
        await using var up = await FakeUpstream.StartAsync(async (ctx, _) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(ParserTests.AnthropicStream[..ParserTests.AnthropicStream.IndexOf("event: message_delta", StringComparison.Ordinal)]);
            await ctx.Response.Body.FlushAsync();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { }
        });
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Messages, Body);
        await (await r.Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[300]);
        var clock = Stopwatch.StartNew();
        await hub.StopAsync();
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 9);
        using var db = hub.Db.CreateDbContext();
        Assert.Equal((UsageStatus.Aborted, 10), (db.Usage.Single().Status, db.Usage.Single().InputTokens));
    }

    [Fact]
    public async Task Personal_logins_are_not_accepted_as_connections()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url, db =>
        {
            db.Connections.Local.Single(c => c.Id == 1).KeyEncrypted = Hub.Secrets.Encrypt("sk-ant-oat01-someone");
            db.Connections.Local.Single(c => c.Id == 2).BaseUrl = "https://chatgpt.com/backend-api/codex";
        });
        using var a = await hub.SendAsync(Messages, Body);
        using var b = await hub.SendAsync("/gw/openai/v1/responses", """{"model":"gpt-6.2-sol"}""");
        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (a.StatusCode, b.StatusCode));
        Assert.Empty(up.Requests);
    }

    [Fact]
    public async Task Leaving_before_any_answer_still_counts_the_prompt()
    {
        await using var up = await FakeUpstream.StartAsync(async (ctx, _) => { try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { } });
        await using var hub = await Hub.StartAsync(up.Url);
        using var cts = new CancellationTokenSource();
        var body = JsonSerializer.Serialize(new { model = "claude-opus-5-6", messages = new[] { new { content = new string('x', 4000) } } });
        var pending = hub.Client.SendAsync(hub.Post(Messages, body), cts.Token);
        await Hub.WaitAsync(() => !up.Requests.IsEmpty);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var u = Assert.Single(await hub.UsageAsync());
        Assert.Equal((UsageStatus.Aborted, true), (u.Status, u.Estimated));
        Assert.InRange(u.InputTokens, 1000, 1010);
    }

    [Fact]
    public async Task Requests_beyond_the_slots_wait_then_get_429()
    {
        var go = new TaskCompletionSource();
        await using var up = await FakeUpstream.StartAsync(async (ctx, s) => { await go.Task; await FakeUpstream.Json(Reply)(ctx, s); });
        await using var hub = await Hub.StartAsync(up.Url, db => db.Users.Local.Single().MaxConcurrentRequests = 1);
        hub.Settings.Current = new() { QueueWaitSeconds = 1 };
        var first = hub.SendAsync(Messages, Body);
        await Hub.WaitAsync(() => up.Requests.Count == 1);
        var clock = Stopwatch.StartNew();
        using var second = await hub.SendAsync(Messages, Body);
        Assert.Equal((HttpStatusCode.TooManyRequests, "queue_timeout"), (second.StatusCode, second.Headers.GetValues("x-agenthub-error").Single()));
        Assert.False(second.Headers.Contains("x-should-retry"));
        Assert.True(clock.ElapsedMilliseconds >= 900);

        hub.Settings.Current = new() { QueueWaitSeconds = 30 };
        var third = hub.SendAsync(Messages, Body);
        await Hub.WaitAsync(() => hub.Metrics.QueueLength == 1);
        Assert.Single(up.Requests);
        go.SetResult();
        using var a = await first;
        using var b = await third;
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (a.StatusCode, b.StatusCode));
    }

    [Theory]
    [InlineData("/gw/anthropic/v1/messages", "{", "invalid_body", 400)]
    [InlineData("/gw/anthropic/v1/messages", "{}", "model_missing", 400)]
    [InlineData("/gw/openai/v1/responses", """{"model":"gpt-6.2-sol","background":true}""", "background_not_supported", 400)]
    [InlineData("/gw/anthropic/v1/messages/batches", "{}", "not_found", 404)]
    [InlineData("/gw/gemini/v1beta/models/x:embedContent", "{}", "not_found", 404)]
    [InlineData("/gw/sub/codex/..%2Fme", "{}", "not_found", 404)]
    public async Task Odd_requests_stop_here(string path, string body, string code, int status)
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(path, body);
        Assert.Equal((status, code), ((int)r.StatusCode, r.Headers.GetValues("x-agenthub-error").Single()));
        Assert.Empty(up.Requests);
    }

    [Fact]
    public async Task Request_size_and_encoding()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url);
        // Above Kestrel's default of 30 MB, below ours.
        var big = $$"""{"model":"claude-opus-5-6","x":"{{new string('a', 40 * 1024 * 1024)}}"}""";
        using (var r = await hub.SendAsync(Messages, big)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(big.Length, up.Requests.Single().Body.Length);

        using var zip = new MemoryStream();
        using (var z = new GZipStream(zip, CompressionMode.Compress, true)) z.Write(Encoding.UTF8.GetBytes(Body));
        foreach (var (encoding, status) in new[] { ("gzip", 200), ("zstd", 415) })
        {
            using var m = hub.Post(Messages, "");
            m.Content = new ByteArrayContent(zip.ToArray());
            m.Content.Headers.ContentEncoding.Add(encoding);
            using var r = await hub.Client.SendAsync(m);
            Assert.Equal(status, (int)r.StatusCode);
        }
        Assert.Equal((Body, null), (up.Requests.Last().Text, up.Requests.Last().Header("Content-Encoding")));

        using var huge = hub.Post(Messages, "");
        huge.Content = new ByteArrayContent(new byte[65 * 1024 * 1024]);
        huge.Headers.ExpectContinue = true;
        using var tooBig = await hub.Client.SendAsync(huge);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooBig.StatusCode);
    }

    [Fact]
    public async Task Probes_and_websockets()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url);
        using var hello = await hub.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/gw/anthropic/api/hello"));
        Assert.Equal(HttpStatusCode.OK, hello.StatusCode);
        using var ws = await hub.Client.GetAsync("/gw/openai/v1/responses");
        Assert.Equal(HttpStatusCode.UpgradeRequired, ws.StatusCode);
        using var upgrade = new HttpRequestMessage(HttpMethod.Get, "/gw/sub/codex/responses");
        upgrade.Headers.TryAddWithoutValidation("Connection", "Upgrade");
        upgrade.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        using var codex = await hub.Client.SendAsync(upgrade);
        Assert.Equal(HttpStatusCode.UpgradeRequired, codex.StatusCode); // Codex then falls back to plain HTTP
    }

    [Fact]
    public async Task Last_seen_is_written_once_and_activity_is_open_during_a_request()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url);
        DateTime? Seen() { using var db = hub.Db.CreateDbContext(); return db.Devices.Single().LastSeenUtc; }
        (await hub.SendAsync(Messages, Body)).Dispose();
        await Hub.WaitAsync(() => Seen() is not null);
        var first = Seen();
        (await hub.SendAsync(Messages, Body)).Dispose();
        await Task.Delay(300);
        Assert.Equal(first, Seen());
        Assert.NotNull(hub.Services.GetRequiredService<IActivityTracker>().LastActivityUtc(1));
    }

    [Fact]
    public async Task Many_requests_at_once_are_all_counted()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Sse(ParserTests.AnthropicStream, 64));
        await using var hub = await Hub.StartAsync(up.Url, db => db.Users.Local.Single().MaxConcurrentRequests = 50);
        await Parallel.ForAsync(0, 300, new ParallelOptions { MaxDegreeOfParallelism = 80 }, async (_, _) =>
        {
            using var r = await hub.SendAsync(Messages, Body);
            Assert.Equal(ParserTests.AnthropicStream, await r.Content.ReadAsStringAsync());
        });
        var rows = await hub.UsageAsync(300);
        Assert.Equal((300, 300 * 42), (rows.Count, rows.Sum(u => u.OutputTokens)));
        await Hub.WaitAsync(() => hub.Metrics is { InFlight: 0, QueueLength: 0 });
    }
}
