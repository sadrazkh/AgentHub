using AgentHub.Core.Workspaces;
using Docker.DotNet;

namespace AgentHub.Runner;

public static class RunnerApi
{
    public const string TokenHeader = "X-Runner-Token";

    public static void MapRunner(this WebApplication app, RunnerOptions options)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path != "/health" && !RunnerRules.TokenMatches(options.Token, context.Request.Headers[TokenHeader]))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new RunnerError("invalid", "توکن رانر درست نیست."));
                return;
            }
            await next(context);
        });

        app.MapGet("/health", () => Results.Text("ok"));

        var api = app.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var log = context.HttpContext.RequestServices.GetRequiredService<ILogger<WorkspaceManager>>();
            try
            {
                if (context.HttpContext.Request.RouteValues.TryGetValue("username", out var username) && !RunnerRules.IsUsername(username as string))
                    throw RunnerRules.Invalid("نام کاربری معتبر نیست.");
                return await next(context);
            }
            catch (RunnerException e)
            {
                return Error(e.Code, e.Message);
            }
            catch (Exception e) when (e is DockerApiException or HttpRequestException or IOException or TimeoutException)
            {
                log.LogError(e, "Docker call failed.");
                return Error("docker_error", "داکر درخواست را انجام نداد. گزارش کانتینر رانر را ببینید.");
            }
        });

        api.MapGet("/host", (IHostProbe host, CancellationToken ct) => host.ReadAsync(ct));
        api.MapGet("/workspaces", (WorkspaceManager w, CancellationToken ct) => w.ListAsync(ct));
        api.MapGet("/workspaces/{username}", (string username, WorkspaceManager w, CancellationToken ct) => w.GetAsync(username, ct));
        // Started work is finished even if the hub hangs up, so a workspace is not left half built.
        api.MapPut("/workspaces/{username}", (string username, WorkspaceSpec? spec, WorkspaceManager w) =>
        {
            RunnerRules.Check(spec);
            return w.EnsureAsync(username, spec!, CancellationToken.None);
        });
        api.MapDelete("/workspaces/{username}", async (string username, WorkspaceManager w) =>
        {
            await w.RemoveAsync(username, CancellationToken.None);
            return Results.NoContent();
        });
        api.MapPost("/workspaces/{username}/stop", async (string username, WorkspaceManager w) =>
        {
            await w.StopAsync(username, CancellationToken.None);
            return Results.NoContent();
        });
        api.MapPost("/workspaces/{username}/pairing", (string username, PairingRequest? request, WorkspaceManager w, CancellationToken ct) =>
            w.PairAsync(username, request, ct));
    }

    private static IResult Error(string code, string message) => Results.Json(new RunnerError(code, message), statusCode: code switch
    {
        "invalid" => StatusCodes.Status400BadRequest,
        "not_found" => StatusCodes.Status404NotFound,
        "not_running" or "host_full" => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status502BadGateway,
    });
}
