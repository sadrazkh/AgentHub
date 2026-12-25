using System.Net;
using System.Runtime.CompilerServices;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: InternalsVisibleTo("AgentHub.Tests")]

namespace AgentHub.Web.Gateway;

public static class GatewayExtensions
{
    public static IServiceCollection AddHubGateway(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(SubscriptionUpstreams.Default);
        services.TryAddSingleton(_ => CreateHttp());

        services.AddSingleton<LimitService>();
        services.AddSingleton<ILimitService>(sp => sp.GetRequiredService<LimitService>());
        services.AddSingleton<IActivityTracker, ActivityTracker>();
        services.AddSingleton<GatewayMetrics>();
        services.AddSingleton<ConcurrencyGate>();
        services.AddSingleton<Admission>();
        services.AddSingleton<GatewayWriter>();
        services.AddSingleton<HubCache>();
        services.AddSingleton<IHubCache>(sp => sp.GetRequiredService<HubCache>());
        services.AddSingleton<ModelCatalog>();
        services.AddSingleton<GatewayHandler>();

        // Stopped in reverse order, after Kestrel: the ledger closes last.
        services.AddHostedService(sp => sp.GetRequiredService<LimitService>());
        services.AddHostedService(sp => sp.GetRequiredService<GatewayWriter>());
        services.AddHostedService(sp => sp.GetRequiredService<HubCache>());
        return services;
    }

    /// <summary>One handler for all upstream calls. No overall timeout: a reply may think for many minutes.</summary>
    private static HttpMessageInvoker CreateHttp() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ResponseDrainTimeout = TimeSpan.Zero, // an abandoned reply must stop at once, not be read to its end
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        EnableMultipleHttp2Connections = true,
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(20),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
    });

    public static void MapHubGateway(this WebApplication app)
    {
        var handler = app.Services.GetRequiredService<GatewayHandler>();
        // The gateway checks its own keys; the panel's cookie rules do not apply here.
        var gw = app.MapGroup("/gw").AllowAnonymous().DisableAntiforgery();

        // Anthropic, shared API connections
        const ProviderKind anthropic = ProviderKind.Anthropic, openAi = ProviderKind.OpenAI, gemini = ProviderKind.Gemini;
        gw.MapMethods("/anthropic/api/hello", ["HEAD", "GET"], () => Results.Ok());
        Pool(HttpMethods.Post, "/anthropic/v1/messages", anthropic, GatewayOperation.Generate, "/v1/messages");
        Pool(HttpMethods.Post, "/anthropic/v1/messages/count_tokens", anthropic, GatewayOperation.Count, "/v1/messages/count_tokens");
        Models("/anthropic/v1/models", anthropic);

        // OpenAI
        Pool(HttpMethods.Post, "/openai/v1/responses", openAi, GatewayOperation.Generate, "/v1/responses");
        Pool(HttpMethods.Post, "/openai/v1/responses/compact", openAi, GatewayOperation.Generate, "/v1/responses/compact");
        Pool(HttpMethods.Post, "/openai/v1/responses/input_tokens", openAi, GatewayOperation.Count, "/v1/responses/input_tokens");
        Pool(HttpMethods.Post, "/openai/v1/chat/completions", openAi, GatewayOperation.Generate, "/v1/chat/completions");
        Models("/openai/v1/models", openAi);
        gw.MapGet("/openai/v1/responses", NoWebSocket);

        // Gemini: the model and the action share one path segment
        gw.MapPost("/gemini/v1beta/models/{call}", (HttpContext ctx, string call) =>
        {
            var colon = call.LastIndexOf(':');
            var action = colon < 0 ? "" : call[(colon + 1)..];
            GatewayOperation? operation = action switch
            {
                "generateContent" or "streamGenerateContent" => GatewayOperation.Generate,
                "countTokens" => GatewayOperation.Count,
                _ => null,
            };
            return operation is { } op && GatewayHandler.IsPlainPath(call[..colon])
                ? handler.HandleAsync(ctx, new(gemini, AccessMode.ApiPool, op, "/v1beta/models/{0}:" + action, call[..colon]))
                : NotFound(ctx, gemini);
        });
        Models("/gemini/v1beta/models", gemini);

        // The person's own Claude login
        gw.MapMethods("/sub/anthropic/api/hello", ["HEAD", "GET"], () => Results.Ok());
        gw.MapPost("/sub/anthropic/v1/messages", ctx => handler.HandleAsync(ctx, new(anthropic, AccessMode.OwnSubscription, GatewayOperation.Generate, "/v1/messages")));
        gw.MapPost("/sub/anthropic/v1/messages/count_tokens", ctx => handler.HandleAsync(ctx, new(anthropic, AccessMode.OwnSubscription, GatewayOperation.Count, "/v1/messages/count_tokens")));
        gw.MapGet("/sub/anthropic/v1/{**rest}", (HttpContext ctx, string? rest) => Read(ctx, anthropic, "/v1/" + rest));

        // The person's own ChatGPT login (experimental)
        gw.MapPost("/sub/codex/{**rest}", (HttpContext ctx, string? rest) => GatewayHandler.IsPlainPath("/" + rest)
            ? handler.HandleAsync(ctx, new(openAi, AccessMode.OwnSubscription, GatewayOperation.Generate, "/" + rest))
            : NotFound(ctx, openAi));
        gw.MapGet("/sub/codex/{**rest}", (HttpContext ctx, string? rest) =>
            ctx.Request.Headers.Upgrade.Count > 0 ? NoWebSocket(ctx) : Read(ctx, openAi, "/" + rest));

        gw.Map("/{**rest}", ctx => NotFound(ctx, ctx.Request.Path.StartsWithSegments("/gw/anthropic") || ctx.Request.Path.StartsWithSegments("/gw/sub/anthropic")
            ? anthropic : ctx.Request.Path.StartsWithSegments("/gw/gemini") ? gemini : openAi));

        void Pool(string method, string route, ProviderKind provider, GatewayOperation operation, string path) =>
            gw.MapMethods(route, [method], ctx => handler.HandleAsync(ctx, new(provider, AccessMode.ApiPool, operation, path)));

        void Models(string route, ProviderKind provider)
        {
            gw.MapGet(route, ctx => handler.HandleAsync(ctx, new(provider, AccessMode.ApiPool, GatewayOperation.Models, "")));
            gw.MapGet(route + "/{id}", (HttpContext ctx, string id) => handler.HandleAsync(ctx, new(provider, AccessMode.ApiPool, GatewayOperation.Models, "", id)));
        }

        Task Read(HttpContext ctx, ProviderKind provider, string path) => GatewayHandler.IsPlainPath(path)
            ? handler.HandleAsync(ctx, new(provider, AccessMode.OwnSubscription, GatewayOperation.Read, path))
            : NotFound(ctx, provider);
    }

    /// <summary>426 makes Codex fall back from its WebSocket transport to plain HTTP, which can be metered.</summary>
    private static Task NoWebSocket(HttpContext ctx) =>
        GatewayErrors.WriteAsync(ctx, ProviderKind.OpenAI, 426, "websocket_not_supported", "این درگاه WebSocket ندارد؛ از HTTP استفاده کنید.");

    private static Task NotFound(HttpContext ctx, ProviderKind provider) =>
        GatewayErrors.WriteAsync(ctx, provider, 404, "not_found", "این مسیر در درگاه وجود ندارد.");
}
