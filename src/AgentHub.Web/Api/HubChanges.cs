using AgentHub.Web.Auth;
using AgentHub.Web.Gateway;

namespace AgentHub.Web.Api;

/// <summary>Makes a saved admin change take effect at once in the in-memory caches.</summary>
public sealed class HubChanges(IHubCache cache, LiveUsers users)
{
    // No cancellation: the change is already saved, so the caches must follow even if the browser left.
    public async Task PublishAsync(int? userId = null)
    {
        if (userId is { } id) users.Forget(id);
        await cache.ReloadAsync(); // also the limit rules, one reload at a time
    }
}
