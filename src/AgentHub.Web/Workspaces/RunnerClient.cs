using System.Net.Http.Json;
using System.Text.Json;
using AgentHub.Core;
using AgentHub.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Workspaces;

public sealed class RunnerClient : IRunnerClient, IDisposable
{
    public const string TokenHeader = "X-Runner-Token";
    private readonly HttpClient _http;

    public RunnerClient(IOptions<HubOptions> hub)
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(3), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }) { BaseAddress = new Uri(hub.Value.RunnerUrl.TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan };
        if (hub.Value.RunnerToken != "") _http.DefaultRequestHeaders.Add(TokenHeader, hub.Value.RunnerToken);
    }

    public async Task<IReadOnlyList<WorkspaceStatus>> ListAsync(CancellationToken ct) =>
        await SendAsync<List<WorkspaceStatus>>(HttpMethod.Get, "workspaces", null, 15, ct);

    public async Task<WorkspaceStatus> GetAsync(string username, CancellationToken ct)
    {
        try { return await SendAsync<WorkspaceStatus>(HttpMethod.Get, Path(username), null, 15, ct); }
        catch (RunnerException e) when (e.Code == "not_found") { return new WorkspaceStatus(username, "missing", null, null, null); }
    }

    public Task<WorkspaceStatus> EnsureAsync(string username, WorkspaceSpec spec, CancellationToken ct) =>
        SendAsync<WorkspaceStatus>(HttpMethod.Put, Path(username), spec, 180, ct);

    public async Task StopAsync(string username, CancellationToken ct)
    {
        try { await SendAsync(HttpMethod.Post, Path(username) + "/stop", null, 60, ct); }
        catch (RunnerException e) when (e.Code is "not_found" or "not_running") { }
    }

    public async Task RemoveAsync(string username, CancellationToken ct)
    {
        try { await SendAsync(HttpMethod.Delete, Path(username), null, 60, ct); }
        catch (RunnerException e) when (e.Code == "not_found") { }
    }

    public Task<PairingResult> PairAsync(string username, PairingRequest request, CancellationToken ct) =>
        SendAsync<PairingResult>(HttpMethod.Post, Path(username) + "/pairing", request, 30, ct);

    public Task<HostStatus> HostAsync(CancellationToken ct) => SendAsync<HostStatus>(HttpMethod.Get, "host", null, 15, ct);

    private static string Path(string username) => "workspaces/" + Uri.EscapeDataString(username);

    private Task<T> SendAsync<T>(HttpMethod method, string path, object? body, int seconds, CancellationToken ct) =>
        SendAsync(method, path, body, seconds, async (response, token) =>
            await response.Content.ReadFromJsonAsync<T>(token) ?? throw new JsonException("Empty answer."), ct);

    private Task SendAsync(HttpMethod method, string path, object? body, int seconds, CancellationToken ct) =>
        SendAsync(method, path, body, seconds, (_, _) => Task.FromResult(true), ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, int seconds,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, body.GetType()) };
            using var response = await _http.SendAsync(request, timeout.Token);
            if (response.IsSuccessStatusCode) return await read(response, timeout.Token);
            throw Failure(await ReadErrorAsync(response, timeout.Token));
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new RunnerException("runner_unavailable", "سرویس اجرای فضاهای کاری پاسخ نمی‌دهد. چند لحظه دیگر دوباره تلاش کنید.");
        }
    }

    private static async Task<RunnerError> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            if (await response.Content.ReadFromJsonAsync<RunnerError>(ct) is { Code: not null } error) return error;
        }
        catch (JsonException) { }
        return new RunnerError((int)response.StatusCode == 404 ? "not_found" : "docker_error", "");
    }

    private static RunnerException Failure(RunnerError error) => new(error.Code, error.Code switch
    {
        "host_full" => "سرور الان جای خالی برای روشن کردن فضای کاری ندارد. وقتی فضای کاری دیگری خاموش شود دوباره تلاش کنید.",
        "not_found" => "این فضای کاری روی سرور ساخته نشده است.",
        "not_running" => "این فضای کاری روشن نیست.",
        "invalid" => "تنظیمات این فضای کاری پذیرفته نشد. پردازنده و حافظهٔ آن را بررسی کنید.",
        _ => "روشن یا خاموش کردن فضای کاری روی سرور با خطا روبه‌رو شد."
    });

    public void Dispose() => _http.Dispose();
}
