using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Dispatch.Infrastructure.Http;

internal static class LocalListener
{
    /// <summary>
    /// Listens on this computer only, or on every network interface. "localhost" is both 127.0.0.1 and ::1, and a client that
    /// tries the one nobody listens on first can lose about two seconds, so both are covered.
    /// </summary>
    public static void ListenLocal(this KestrelServerOptions kestrel, bool everyInterface, int port, HttpProtocols protocols)
    {
        if (everyInterface)
            kestrel.ListenAnyIP(port, o => o.Protocols = protocols);
        else if (port == 0)
            kestrel.Listen(IPAddress.Loopback, 0, o => o.Protocols = protocols); // Kestrel cannot pick one free port for both addresses.
        else
            kestrel.ListenLocalhost(port, o => o.Protocols = protocols);
    }
}
