using System.Buffers;
using System.IO.Compression;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Pricing;
using Microsoft.AspNetCore.Http.Features;

namespace AgentHub.Web.Gateway;

/// <summary>Passing the answer back, and writing down what it used.</summary>
internal sealed partial class GatewayHandler
{
    private const int ChunkBytes = 16 * 1024;

    /// <summary>
    /// The final numbers come a moment after the last visible text, so a client that leaves there would hide its
    /// reasoning tokens. This long we listen on. It is short because leaving is also how a person stops an agent,
    /// and that has to stop the spending.
    /// </summary>
    internal static readonly TimeSpan ListenOn = TimeSpan.FromSeconds(3);
    private const int ListenOnBytes = 4 * 1024 * 1024;

    /// <summary>Streams the answer through, reading usage on the way.</summary>
    /// <param name="upstreamModel">Null when the answer is not metered.</param>
    private async Task RelayAsync(Exchange x, HttpResponseMessage response, ConnectionEntry? connection, string? upstreamModel)
    {
        x.Body?.Dispose(); // no other attempt follows, and an answer can take an hour
        var ctx = x.Context;
        var status = (int)response.StatusCode;
        var ok = status < 300;
        var metered = upstreamModel is not null && x.Call.Operation == GatewayOperation.Generate;
        var parser = metered && ok
            ? UsageParser.For(x.Call.Provider, x.Model, upstreamModel!, x.TextBytes, time.GetUtcNow().UtcDateTime, x.Info?.ImageModel) : null;
        using var meter = parser is null ? null
            : new ResponseMeter(parser, response.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true);

        using var cut = CancellationTokenSource.CreateLinkedTokenSource(x.Stop);
        using var onLeave = ctx.RequestAborted.Register(() => cut.CancelAfter(parser is { Complete: false } ? ListenOn : TimeSpan.Zero));
        var here = true;   // the client
        var ended = false; // the answer, normally
        var broken = false;
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            await using var source = Decoded(await response.Content.ReadAsStreamAsync(cut.Token), response, out var decoded);
            HeaderRules.CopyResponse(response, ctx.Response, HeaderRules.RetryAfter(response, time.GetUtcNow()), decoded);
            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            here = await PassOnAsync(ctx.Response, default, x.Ct);

            var left = ListenOnBytes;
            while (here || parser is { Complete: false } && left > 0)
            {
                var n = await source.ReadAsync(buffer, cut.Token);
                if (n == 0) { ended = true; break; }
                meter?.Feed(buffer.AsSpan(0, n));
                if (here) here = await PassOnAsync(ctx.Response, buffer.AsMemory(0, n), x.Ct);
                else left -= n;
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            broken = !cut.IsCancellationRequested;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // A clean end would pass a broken reply off as a whole one.
            if (!ended || !here) ctx.Abort();
            if (metered)
            {
                meter?.Finish(ended && parser?.Failed != true);
                var outcome = here && (broken || ended && !ok || parser is { Failed: true }) ? UsageStatus.UpstreamError
                    : here && (ended || parser is { Complete: true }) ? UsageStatus.Ok : UsageStatus.Aborted; // some leave right after the last event
                Record(x, connection, status, outcome, parser is { Complete: false } or { Guessed: true }, parser?.Result() ?? []);
            }
        }
    }

    /// <summary>False when the client is gone.</summary>
    private static async Task<bool> PassOnAsync(HttpResponse response, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        try
        {
            if (!response.HasStarted) await response.StartAsync(ct);
            if (!bytes.IsEmpty) await response.Body.WriteAsync(bytes, ct);
            await response.Body.FlushAsync(ct);
            return !ct.IsCancellationRequested;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { return false; }
    }

    /// <summary>We ask for identity; some services compress anyway, and then the counts must still be readable.</summary>
    private static Stream Decoded(Stream source, HttpResponseMessage response, out bool decoded)
    {
        var encoding = response.Content.Headers.ContentEncoding.Count == 1 ? response.Content.Headers.ContentEncoding.First().ToLowerInvariant() : "";
        decoded = encoding is "gzip" or "br" or "deflate";
        return encoding switch
        {
            "gzip" => new GZipStream(source, CompressionMode.Decompress),
            "br" => new BrotliStream(source, CompressionMode.Decompress),
            "deflate" => new ZLibStream(source, CompressionMode.Decompress),
            _ => source,
        };
    }

    // ---- usage ----

    private static List<UsagePart> Unanswered(Exchange x) => [new(null, new TokenUsage { Input = x.TextBytes / 4 })];

    /// <summary>
    /// One row for the model that was asked for, and one more per further model billed, marked as belonging to the
    /// same request.
    /// </summary>
    private void Record(Exchange x, ConnectionEntry? connection, int httpStatus, UsageStatus status, bool estimated, List<UsagePart> parts)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var asked = new UsagePart(null, new TokenUsage()); // there even if only another model answered
        foreach (var group in parts.Prepend(asked).GroupBy(p => p.Model ?? x.Model, StringComparer.OrdinalIgnoreCase))
        {
            // Passes are priced one by one: the long-prompt rate depends on the size of each.
            decimal cost = 0;
            var known = true;
            foreach (var p in group)
            {
                var c = limits.Prices.Cost(x.Call.Provider, group.Key, p.Usage, connection?.PriceMultiplier ?? 1m);
                known &= c is not null;
                cost += c ?? 0;
            }
            var main = ReferenceEquals(group.First(), asked);
            limits.Record(new UsageRecord
            {
                AtUtc = now, UserId = x.Device.UserId, DeviceId = x.Device.Id, Provider = x.Call.Provider, Mode = x.Call.Mode,
                ConnectionId = connection?.Id, Model = group.Key,
                InputTokens = group.Sum(p => p.Usage.Input), OutputTokens = group.Sum(p => p.Usage.Output),
                CacheReadTokens = group.Sum(p => p.Usage.CacheRead), CacheWriteTokens = group.Sum(p => p.Usage.CacheWrite),
                CostUsd = cost, PriceKnown = known, Estimated = estimated && main, Status = status, HttpStatus = main ? httpStatus : LimitService.SameRequest,
                DurationMs = (int)Math.Min(int.MaxValue, x.Clock.ElapsedMilliseconds),
            }, x.Device.GroupId);
        }
    }
}
