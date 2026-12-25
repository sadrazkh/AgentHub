using AgentHub.Core;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Proxy;

public enum HostKind { Unknown, Portal, Work, Internal }

public sealed class HubHosts
{
    private readonly string _scheme, _portal, _work, _internal;

    public HubHosts(IOptions<HubOptions> options)
    {
        var o = options.Value;
        if (o.PublicScheme is not ("https" or "http")) throw new InvalidOperationException("AgentHub:PublicScheme must be https or http.");
        _scheme = o.PublicScheme;
        _portal = Normalise(o.PortalHost);
        _work = Normalise(o.WorkHost);
        _internal = new Uri(o.InternalGatewayUrl).Authority.ToLowerInvariant();
        // On one host, code in a workspace would share the panel's origin and could act as the person.
        if (_portal == _work) throw new InvalidOperationException("AgentHub:WorkHost must differ from AgentHub:PortalHost.");
    }

    public string PortalOrigin => $"{_scheme}://{_portal}";
    public string WorkOrigin => $"{_scheme}://{_work}";
    public string WorkHost => _work;
    public string Scheme => _scheme;

    public HostKind KindOf(HostString host)
    {
        var name = Normalise(host.Value ?? "");
        return name == _portal ? HostKind.Portal : name == _work ? HostKind.Work : name == _internal ? HostKind.Internal : HostKind.Unknown;
    }

    private string Normalise(string host)
    {
        host = host.Trim().ToLowerInvariant();
        var defaultPort = _scheme == "https" ? ":443" : ":80";
        return host.EndsWith(defaultPort, StringComparison.Ordinal) ? host[..^defaultPort.Length] : host;
    }
}
