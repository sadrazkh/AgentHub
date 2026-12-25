namespace AgentHub.Web.Api;

/// <summary>An error for the caller. The message is shown to people, so it is Persian.</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    public static ApiException Invalid(string code, string message) => new(400, code, message);
    public static ApiException Conflict(string code, string message) => new(409, code, message);
    public static ApiException NotFound(string message = "موردی با این مشخصات پیدا نشد.") => new(404, "not_found", message);

    public Task WriteAsync(HttpContext ctx)
    {
        ctx.Response.StatusCode = Status;
        return ctx.Response.WriteAsJsonAsync(new { error = Code, message = Message });
    }
}
