namespace AgentHub.Core;

/// <summary>Deployment configuration, section "AgentHub" (env: AgentHub__DataDir ...).</summary>
public sealed class HubOptions
{
    public const string Section = "AgentHub";

    public string DataDir { get; set; } = "data";
    /// <summary>Base64, 32 bytes. Encrypts API keys at rest. Moves with the server.</summary>
    public string MasterKey { get; set; } = "";
    /// <summary>Host of the panel and gateway, e.g. hub.example.com[:port].</summary>
    public string PortalHost { get; set; } = "localhost:8080";
    /// <summary>Host that serves the signed-in user's own workspace, e.g. code.example.com. Must differ from PortalHost.</summary>
    public string WorkHost { get; set; } = "127.0.0.1:8080";
    public string PublicScheme { get; set; } = "https";
    public string RunnerUrl { get; set; } = "http://runner:8090";
    public string RunnerToken { get; set; } = "";
    /// <summary>Gateway origin as seen from inside a workspace container.</summary>
    public string InternalGatewayUrl { get; set; } = "http://hub:8080/gw";
    /// <summary>{0} = username.</summary>
    public string WorkspaceUrlTemplate { get; set; } = "http://ah-ws-{0}:3773";
    /// <summary>Creates user "admin" on first start only.</summary>
    public string BootstrapAdminPassword { get; set; } = "";

    public string DatabasePath => Path.Combine(DataDir, "hub", "hub.db");
}
