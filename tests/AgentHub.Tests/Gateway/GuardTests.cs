using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AgentHub.Tests.Gateway;

/// <summary>What one key must not be able to do to the hub, to other people, or to its own bill.</summary>
public class GuardTests
{
    private const string Messages = "/gw/anthropic/v1/messages", Responses = "/gw/openai/v1/responses", Chat = "/gw/openai/v1/chat/completions";
    private const string Generate = "/gw/gemini/v1beta/models/gemini-3.6-flash:generateContent", Stream = "/gw/gemini/v1beta/models/gemini-3.6-flash:streamGenerateContent";
    private const string Body = """{"model":"claude-opus-5-6","messages":[]}""";
    private const string Reply = """{"type":"message","content":[],"usage":{"input_tokens":10,"output_tokens":5}}""";
    private const string OpenAiReply = """{"object":"response","usage":{"input_tokens":1,"output_tokens":1}}""";

    private static string? Code(HttpResponseMessage r) => r.Headers.TryGetValues("x-agenthub-error", out var v) ? v.Single() : null;

    private static void SecondConnection(HubDbContext db, string url) => db.Connections.Add(Hub.Connection(9, ProviderKind.Anthropic, url, "second-key", 200));

    /// <summary>A request on a bare socket: HttpClient would not send these.</summary>
    private static async Task<TcpClient> RawAsync(Hub hub, string key, long length, string headers, params byte[][] body)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, hub.Client.BaseAddress!.Port);
        await tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"POST {Messages} HTTP/1.1\r\nHost: localhost\r\nx-api-key: {key}\r\nContent-Length: {length}\r\nConnection: close\r\n{headers}\r\n"));
        foreach (var part in body) await tcp.GetStream().WriteAsync(part);
        return tcp;
    }

    private static async Task<string> AnswerAsync(TcpClient tcp)
    {
        var head = new byte[4096];
        return Encoding.UTF8.GetString(head, 0, await tcp.GetStream().ReadAsync(head).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- memory ----

    [Fact]
    public async Task Open_requests_per_user_are_capped_before_their_bodies_are_read()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url);
        var open = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 36; i++) open.Add(await RawAsync(hub, hub.Key, 64 * 1024 * 1024, "", "{"u8.ToArray())); // 4 slots + 32 waiting
            await Task.Delay(300);
            using var more = await hub.SendAsync(Messages, Body);
            Assert.Equal((HttpStatusCode.TooManyRequests, "too_many_requests", false), (more.StatusCode, Code(more), more.Headers.Contains("x-should-retry")));
            Assert.NotNull(more.Headers.RetryAfter);
            using var count = await hub.SendAsync(Messages + "/count_tokens", Body);
            Assert.Equal(HttpStatusCode.TooManyRequests, count.StatusCode);
        }
        finally { open.ForEach(t => t.Dispose()); }
        await Task.Delay(300);
        using var later = await hub.SendAsync(Messages, Body);
        Assert.Equal(HttpStatusCode.OK, later.StatusCode);
    }

    [Fact]
    public async Task One_user_cannot_take_all_the_room_for_bodies()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        var other = DeviceKeys.Create();
        await using var hub = await Hub.StartAsync(up.Url, db => db.Users.Add(new User
        {
            Id = 2, Username = "reza", MaxConcurrentRequests = 4, Devices = [new Device { Id = 2, Name = "pc", KeyHash = DeviceKeys.Hash(other), AllowApiPool = true }],
        }));
        var part = new byte[40 * 1024 * 1024];
        Array.Fill(part, (byte)' ');
        var open = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 4; i++) open.Add(await RawAsync(hub, hub.Key, 60 * 1024 * 1024, "", part)); // 160 of 192 MB
            await Task.Delay(500);
            using var last = await RawAsync(hub, hub.Key, 60 * 1024 * 1024, "", part);
            var answer = await AnswerAsync(last);
            Assert.StartsWith("HTTP/1.1 503", answer);
            Assert.Contains("x-agenthub-error: hub_busy", answer);

            var big = $$"""{"model":"claude-opus-5-6","x":"{{new string('a', 60 * 1024 * 1024)}}"}""";
            using var r = await hub.SendAsync(Messages, big, ("x-api-key", other));
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        finally { open.ForEach(t => t.Dispose()); }
    }

    [Fact]
    public async Task A_small_archive_that_unpacks_to_much_counts_with_its_full_size()
    {
        var go = new TaskCompletionSource();
        await using var up = await FakeUpstream.StartAsync(async (ctx, s) => { await go.Task; await FakeUpstream.Json(Reply)(ctx, s); });
        await using var hub = await Hub.StartAsync(up.Url);
        using var zip = new MemoryStream();
        using (var z = new GZipStream(zip, CompressionMode.Compress, true)) z.Write(Encoding.UTF8.GetBytes($$"""{"model":"claude-opus-5-6","x":"{{new string('a', 60 * 1024 * 1024)}}"}"""));
        var all = Enumerable.Range(0, 6).Select(_ =>
        {
            var m = hub.Post(Messages, "");
            m.Content = new ByteArrayContent(zip.ToArray());
            m.Content.Headers.ContentEncoding.Add("gzip");
            return hub.Client.SendAsync(m);
        }).ToList();
        await Hub.WaitAsync(() => all.Count(t => t.IsCompleted) >= 3);
        go.SetResult();
        var codes = (await Task.WhenAll(all)).Select(r => (int)r.StatusCode).Order().ToList();
        Assert.Equal(200, codes[0]);
        Assert.InRange(codes.Count(c => c == 503), 3, 5);
        Assert.All(codes, c => Assert.True(c is 200 or 503));
    }

    [Fact]
    public async Task A_body_is_let_go_when_the_answer_begins()
    {
        var go = new TaskCompletionSource();
        await using var up = await FakeUpstream.StartAsync(async (c, _) =>
        {
            c.Response.ContentType = "text/event-stream";
            await c.Response.WriteAsync(": hello\n\n");
            await c.Response.Body.FlushAsync();
            await go.Task;
        });
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Messages, $$"""{"model":"claude-opus-5-6","x":"{{new string('a', 5_000_000)}}"}""");
        Assert.Equal(5_000_000, up.Requests.Single().Body.Length, 100d);
        await Hub.WaitAsync(() => hub.Services.GetRequiredService<AgentHub.Web.Gateway.Admission>().BytesInUse == 0);
        Assert.Equal(1, hub.Metrics.InFlight);
        go.SetResult();
    }

    // ---- headers that cannot be sent ----

    [Fact]
    public async Task A_header_that_cannot_be_sent_is_left_out_and_harms_nobody()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(up.Url, db => SecondConnection(db, up.Url));
        using var tcp = await RawAsync(hub, hub.Key, Body.Length, "X-Note: سلام\r\nX-Other: yes\r\n", Encoding.UTF8.GetBytes(Body));
        Assert.StartsWith("HTTP/1.1 200", await AnswerAsync(tcp));
        Assert.Equal((null, "yes"), (up.Requests.Single().Header("X-Note"), up.Requests.Single().Header("X-Other")));
        using var after = await hub.SendAsync(Messages, Body);
        Assert.Equal((HttpStatusCode.OK, Hub.AnthropicKey), (after.StatusCode, up.Requests.Last().Header("x-api-key")));
    }

    // ---- pauses ----

    [Theory]
    [InlineData(403, null)]
    [InlineData(500, null)]
    [InlineData(429, null)]
    [InlineData(429, "7200")]
    public async Task One_models_refusal_leaves_the_other_models_alone(int status, string? retry)
    {
        await using var up = await FakeUpstream.StartAsync((c, r) => r.Text.Contains("fable") ? FakeUpstream.Json("{}", status, retry)(c, r) : FakeUpstream.Json(Reply)(c, r));
        await using var hub = await Hub.StartAsync(up.Url, db => SecondConnection(db, up.Url));
        const string fable = """{"model":"claude-fable-5","messages":[]}""";
        using (await hub.SendAsync(Messages, fable)) { }
        using var other = await hub.SendAsync(Messages, Body);
        Assert.Equal((HttpStatusCode.OK, Hub.AnthropicKey), (other.StatusCode, up.Requests.Last().Header("x-api-key")));

        using var again = await hub.SendAsync(Messages, fable);
        if (retry is null) Assert.NotEqual("connections_cooling_down", Code(again)); // every connection failed, so the request is the suspect
        else
        {
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "connections_cooling_down"), (again.StatusCode, Code(again)));
            Assert.InRange(again.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 7100, 7200);
        }

        ApiConnection? stored = null;
        await Hub.WaitAsync(() => { using var db = hub.Db.CreateDbContext(); return (stored = db.Connections.Find(1))!.LastError is not null; });
        Assert.Null(stored!.CooldownUntilUtc);
        Assert.Contains("claude-fable-5", stored.LastError);
    }

    [Fact]
    public async Task A_models_pause_survives_a_reload_until_the_connection_is_saved()
    {
        await using var bad = await FakeUpstream.StartAsync(FakeUpstream.Json("{}", 500));
        await using var good = await FakeUpstream.StartAsync(FakeUpstream.Json(Reply));
        await using var hub = await Hub.StartAsync(bad.Url, db => SecondConnection(db, good.Url));
        (await hub.SendAsync(Messages, Body)).Dispose();
        await Hub.WaitAsync(() => { using var db = hub.Db.CreateDbContext(); return db.Connections.Find(1)!.LastErrorUtc is not null; });
        await hub.ReloadAsync();
        (await hub.SendAsync(Messages, Body)).Dispose();
        Assert.Single(bad.Requests);
        await hub.ChangeAsync(db => { var c = db.Connections.Find(1)!; (c.LastError, c.LastErrorUtc) = (null, null); });
        (await hub.SendAsync(Messages, Body)).Dispose();
        Assert.Equal(2, bad.Requests.Count);
    }

    [Fact]
    public async Task A_connection_that_breaks_during_one_request_is_not_paused_for_all()
    {
        await using var up = await FakeUpstream.StartAsync((c, r) =>
        {
            if (!r.Text.Contains("poison")) return FakeUpstream.Json(Reply)(c, r);
            c.Abort();
            return Task.CompletedTask;
        });
        await using var hub = await Hub.StartAsync(up.Url, db => SecondConnection(db, up.Url));
        using var bad = await hub.SendAsync(Messages, """{"model":"claude-opus-5-6","x":"poison"}""");
        Assert.Equal(HttpStatusCode.BadGateway, bad.StatusCode);
        using var next = await hub.SendAsync(Messages, Body);
        Assert.Equal((HttpStatusCode.OK, Hub.AnthropicKey), (next.StatusCode, up.Requests.Last().Header("x-api-key")));
    }

    [Fact]
    public async Task A_wrong_gemini_key_moves_on_but_its_name_in_an_error_text_does_not()
    {
        var error = """{"error":{"code":400,"message":"API key not valid.","status":"INVALID_ARGUMENT","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"API_KEY_INVALID","domain":"googleapis.com"}]}}""";
        await using var bad = await FakeUpstream.StartAsync(FakeUpstream.Json(error, 400));
        await using var good = await FakeUpstream.StartAsync(FakeUpstream.Json("""{"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1}}"""));
        await using var hub = await Hub.StartAsync(bad.Url, db => db.Connections.Add(Hub.Connection(9, ProviderKind.Gemini, good.Url, "k", 200)));
        for (var i = 0; i < 2; i++)
        {
            using var r = await hub.SendAsync(Generate, """{"contents":[]}""");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        Assert.Single(bad.Requests);

        await hub.ChangeAsync(db => { var c = db.Connections.Find(1)!; c.Provider = ProviderKind.Gemini; c.Priority = 1; c.BaseUrl = good.Url; });
        good.Answer = FakeUpstream.Json("""{"error":{"code":400,"message":"Unknown name \"API_KEY_INVALID\"","details":[{"reason":"BAD"}]}}""", 400);
        for (var i = 0; i < 2; i++)
        {
            using var r = await hub.SendAsync(Generate, """{"contents":[]}""");
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }
    }

    // ---- usage reports ----

    [Fact]
    public async Task Chat_usage_is_asked_for_whatever_the_caller_says()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Sse("data: {\"object\":\"chat.completion.chunk\",\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1}}\n\ndata: [DONE]\n\n"));
        await using var hub = await Hub.StartAsync(up.Url);
        foreach (var options in new[] { "", ",\"stream_options\":null", ",\"stream_options\":{}", ",\"stream_options\":{\"include_usage\":false}", ",\"stream_options\":{\"a\":1,\"include_usage\" : null }" })
        {
            using var r = await hub.SendAsync(Chat, "{\"model\":\"gpt-6.2-sol\",\"stream\":true" + options + ",\"messages\":[]}");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var sent = System.Text.Json.JsonDocument.Parse(up.Requests.Last().Text).RootElement;
            Assert.True(sent.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        }
    }

    [Theory]
    [InlineData(Generate, "?fields=candidates.content", "")]
    [InlineData(Generate, "?%66ields=candidates&$fields=x&alt=proto&prettyPrint=false", "")]
    [InlineData(Stream, "?alt=sse&fields=candidates", "?alt=sse")]
    public async Task Gemini_cannot_be_told_to_leave_out_the_usage(string path, string query, string sent)
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json("{}"));
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(path + query, """{"contents":[]}""", ("x-goog-api-key", hub.Key), ("X-Goog-FieldMask", "candidates"), ("X-HTTP-Method-Override", "GET"), ("Accept", "application/x-protobuf"));
        var seen = Assert.Single(up.Requests);
        Assert.EndsWith("Content" + sent, seen.PathAndQuery);
        Assert.Equal((null, null, null), (seen.Header("X-Goog-FieldMask"), seen.Header("X-HTTP-Method-Override"), seen.Header("Accept")));
    }

    [Fact]
    public async Task Codex_may_leave_out_only_what_the_count_does_not_need()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(OpenAiReply));
        await using var hub = await Hub.StartAsync(up.Url);
        (string, string) key = ("Authorization", "Bearer " + hub.Key);
        (await hub.SendAsync(Responses, """{"model":"gpt-6.2-sol"}""", key, ("x-codex-exclude", "tools,usage.attribution"), ("x-codex-exclude-stream-fields", "delta.sequence_number,reasoning.added.encrypted_content"))).Dispose();
        Assert.Equal(("tools,usage.attribution", "delta.sequence_number,reasoning.added.encrypted_content"), (up.Requests.Last().Header("x-codex-exclude"), up.Requests.Last().Header("x-codex-exclude-stream-fields")));
        (await hub.SendAsync(Responses, """{"model":"gpt-6.2-sol"}""", key, ("x-codex-exclude", "tools, usage"), ("x-codex-exclude-stream-fields", "usage"))).Dispose();
        Assert.Equal(("tools", null), (up.Requests.Last().Header("x-codex-exclude"), up.Requests.Last().Header("x-codex-exclude-stream-fields")));
    }

    /// <summary>Reads until the text "END" and leaves at once.</summary>
    private static async Task LeaveAtEndAsync(Hub hub, string path, string body)
    {
        using var http = new HttpClient(new SocketsHttpHandler { ResponseDrainTimeout = TimeSpan.Zero }) { BaseAddress = hub.Client.BaseAddress };
        using var r = await http.SendAsync(hub.Post(path, body), HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await r.Content.ReadAsStreamAsync());
        while (await reader.ReadLineAsync() is { } line && !line.Contains("END")) { }
    }

    [Fact]
    public async Task Leaving_right_after_the_last_text_does_not_hide_the_reasoning()
    {
        await using var up = await FakeUpstream.StartAsync(async (c, _) =>
        {
            c.Response.ContentType = "text/event-stream";
            await c.Response.WriteAsync("data: {\"type\":\"response.output_text.delta\",\"delta\":\"the answer END\"}\n\n");
            await c.Response.Body.FlushAsync();
            await Task.Delay(1000);
            await c.Response.WriteAsync("data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":5000,\"output_tokens\":60000}}}\n\n");
        });
        await using var hub = await Hub.StartAsync(up.Url);
        await LeaveAtEndAsync(hub, Responses, """{"model":"gpt-6.2-sol","stream":true}""");
        var u = Assert.Single(await hub.UsageAsync());
        Assert.Equal((5000, 60000, false, UsageStatus.Aborted), (u.InputTokens, u.OutputTokens, u.Estimated, u.Status));
    }

    [Fact]
    public async Task Leaving_still_stops_the_provider_within_seconds_and_sealed_reasoning_is_estimated()
    {
        var stopped = new TaskCompletionSource();
        await using var up = await FakeUpstream.StartAsync(async (c, _) =>
        {
            c.Response.ContentType = "text/event-stream";
            await c.Response.WriteAsync("data: {\"type\":\"response.output_item.done\",\"item\":{\"type\":\"reasoning\",\"encrypted_content\":\"" + new string('x', 160_000) + "\"}}\n\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"END\"}\n\n");
            await c.Response.Body.FlushAsync();
            try { await Task.Delay(Timeout.Infinite, c.RequestAborted); } catch (OperationCanceledException) { stopped.SetResult(); }
        });
        await using var hub = await Hub.StartAsync(up.Url);
        await LeaveAtEndAsync(hub, Responses, """{"model":"gpt-6.2-sol","stream":true}""");
        var clock = Stopwatch.StartNew();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.InRange(clock.Elapsed.TotalSeconds, 2, 6);
        var u = Assert.Single(await hub.UsageAsync());
        Assert.True(u.Estimated);
        Assert.InRange(u.OutputTokens, 30_000, 30_010); // three quarters of the base64, four bytes a token
        Assert.Equal(0, hub.Metrics.InFlight);
    }

    // ---- models ----

    [Theory]
    [InlineData("""{"model":"gpt-6.2-sol","tools":[{"type":"image_generation","model":"gpt-image-2"}]}""", "model_blocked")]
    [InlineData("""{"model":"gpt-6.2-sol","tools":[{"model":"gpt-image-2","type":"image_generation"}]}""", "model_blocked")]
    [InlineData("""{"model":"gpt-6.2-sol","tools":[{"type":"image_generation"}]}""", "model_blocked")]
    [InlineData("""{"model":"gpt-6.2-sol","tools":[{"type":"image_generation","model":"x","svg":{"model":"gpt-6.2-astra"}}]}""", "model_blocked")]
    [InlineData("""{"model":"gpt-6.2-sol","input":[{"type":"additional_tools","tools":[{"type":"image_generation","model":"gpt-image-2"}]}]}""", "model_blocked")]
    [InlineData("""{"model":"gpt-6.2-sol","Model":"gpt-6.2-astra"}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","model":"gpt-6.2-sol"}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","background":true,"background":false}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","Background":true}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","bac\u212aground":true}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","background":"true"}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","stream":false,"stream":true}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","stream":true,"stream_options":{},"stream_options":{}}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","stream":true,"Stream_Options":{"include_usage":false}}""", "invalid_body")]
    [InlineData("""{"model":"gpt-6.2-sol","stream":true,"stream_options":{"include_usage":true,"Include_Usage":false}}""", "invalid_body")]
    public async Task Models_and_switches_cannot_be_smuggled_past_the_checks(string body, string code)
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(OpenAiReply));
        await using var hub = await Hub.StartAsync(up.Url, db => db.Limits.AddRange(
            new LimitRule { ModelPattern = "gpt-image*", Metric = LimitMetric.Requests, Window = LimitWindow.Day, Amount = 0 },
            new LimitRule { ModelPattern = "gpt-6*astra", Metric = LimitMetric.Requests, Window = LimitWindow.Day, Amount = 0 }));
        using var r = await hub.SendAsync(Responses, body);
        Assert.Equal((code == "model_blocked" ? 403 : 400, code), ((int)r.StatusCode, Code(r)));
        Assert.Empty(up.Requests);
    }

    [Fact]
    public async Task A_gemini_body_cannot_name_another_model_than_the_address()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json("{}"));
        await using var hub = await Hub.StartAsync(up.Url);
        using var same = await hub.SendAsync(Generate, """{"model":"models/gemini-3.6-flash","contents":[]}""");
        using var other = await hub.SendAsync(Generate, """{"model":"models/gemini-4-carbon","contents":[]}""");
        Assert.Equal((HttpStatusCode.OK, "model_mismatch"), (same.StatusCode, Code(other)));
    }

    [Fact]
    public async Task Images_drawn_by_the_tool_are_billed_on_their_own_model()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json("""
            {"object":"response","output":[{"type":"image_generation_call","status":"completed","result":"AAAA"}],"usage":{"input_tokens":100,"output_tokens":10},
             "tool_usage":{"image_gen":{"input_tokens":1000,"input_tokens_details":{"text_tokens":1000,"image_tokens":0},"output_tokens":2000,"total_tokens":3000},"web_search":{"num_requests":0}}}
            """));
        await using var hub = await Hub.StartAsync(up.Url);
        using var r = await hub.SendAsync(Responses, """{"model":"gpt-6.2-sol","tools":[{"type":"image_generation","model":"gpt-image-2.6-flare"}]}""");
        var rows = await hub.UsageAsync(2);
        Assert.Equal([("gpt-6.2-sol", 100, 10), ("gpt-image-2.6-flare", 1000, 2000)], rows.Select(u => (u.Model, (int)u.InputTokens, (int)u.OutputTokens)));
        Assert.Equal((0.068m, true), (rows[1].CostUsd, rows[1].PriceKnown)); // 1000 x 8 + 2000 x 30, per million
    }

    // ---- counting and waiting ----

    [Fact]
    public async Task A_request_billed_on_two_models_is_one_request()
    {
        await using var up = await FakeUpstream.StartAsync(FakeUpstream.Json(
            """{"type":"message","usage":{"input_tokens":1,"output_tokens":1,"iterations":[{"type":"message","input_tokens":1,"output_tokens":1},{"type":"advisor_message","model":"claude-fable-5","input_tokens":100,"output_tokens":10}]}}"""));
        await using var hub = await Hub.StartAsync(up.Url, db => db.Limits.AddRange(
            new LimitRule { Metric = LimitMetric.Requests, Window = LimitWindow.Day, Amount = 100 },
            new LimitRule { Metric = LimitMetric.Requests, Window = LimitWindow.Day, Amount = 100, ModelPattern = "claude-opus-*" },
            new LimitRule { Metric = LimitMetric.Tokens, Window = LimitWindow.Day, Amount = 100_000, ModelPattern = "claude-fable-*" }));
        (await hub.SendAsync(Messages, Body)).Dispose();
        Assert.Equal(["claude-opus-5-6", "claude-fable-5"], (await hub.UsageAsync(2)).Select(u => u.Model));
        Assert.Equal([1m, 1m, 110m], hub.Services.GetRequiredService<LimitService>().StatesFor(1).Select(s => s.Used));
    }

    [Theory]
    [InlineData("user", 401)]
    [InlineData("device", 401)]
    [InlineData("mode", 403)]
    public async Task A_waiting_request_does_not_outlive_the_permission(string what, int status)
    {
        var go = new TaskCompletionSource();
        await using var up = await FakeUpstream.StartAsync(async (c, r) => { await go.Task; await FakeUpstream.Json(Reply)(c, r); });
        await using var hub = await Hub.StartAsync(up.Url);
        hub.Settings.Current.GlobalMaxConcurrentRequests = 1;
        var running = hub.SendAsync(Messages, Body);
        await Hub.WaitAsync(() => up.Requests.Count == 1);
        var waiting = hub.SendAsync(Messages, Body);
        await Hub.WaitAsync(() => hub.Metrics.QueueLength == 1);
        await hub.ChangeAsync(db =>
        {
            if (what == "user") db.Users.Single().IsActive = false;
            if (what == "device") db.Devices.Single().IsActive = false;
            if (what == "mode") db.Devices.Single().AllowApiPool = false;
        });
        go.SetResult();
        using var a = await running;
        using var b = await waiting;
        Assert.Equal((200, status), ((int)a.StatusCode, (int)b.StatusCode));
        Assert.Single(up.Requests);
    }
}
