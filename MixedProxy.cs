using System.Net;
using System.Net.Sockets;

namespace AetherGui;

// One local port for both protocols: a SOCKS5 greeting starts with 0x05, anything else is HTTP.
// Each connection is handed to the core's matching listener byte for byte.
static class MixedProxy
{
    // Throws SocketException right away when the port is taken; otherwise serves until ct is cancelled.
    // lan: listen on every interface so other devices on the network can use it (no password).
    public static Task Start(int port, CancellationToken ct, bool lan = false)
    {
        var listener = new TcpListener(lan ? IPAddress.Any : IPAddress.Loopback, port);
        listener.Start();
        return AcceptAsync(listener, ct);
    }

    private static async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        try { while (true) _ = HandleAsync(await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false), ct); }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private static async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        using (var core = new TcpClient())
        {
            try
            {
                var app = client.GetStream();
                var first = new byte[1];
                if (await app.ReadAsync(first, ct) == 0) return;
                await core.ConnectAsync(IPAddress.Loopback, first[0] == 5 ? Aether.SocksPort : Aether.CoreHttpPort, ct);
                var tunnel = core.GetStream();
                await tunnel.WriteAsync(first, ct);
                // shortcut: either side closing ends both (no half-close); fine for browsers and CONNECT, revisit if a client needs half-close.
                var outbound = app.CopyToAsync(tunnel, ct);
                var inbound = tunnel.CopyToAsync(app, ct);
                var completed = await Task.WhenAny(outbound, inbound);
                // Close both ends before observing the other copy; it could still be blocked on a read.
                client.Close();
                core.Close();
                var other = completed == outbound ? inbound : outbound;
                try { await other; }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
                await completed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // Do not log request data or emit an activity entry for each local client failure.
                System.Diagnostics.Trace.WriteLine($"[MixedProxy] Connection ended: {ex.GetType().Name}");
            }
        }
    }
}
