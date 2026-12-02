using System.Net;
using System.Net.Sockets;

namespace Infrastructure.AI.Tests.Factories.Support;

/// <summary>Makes a listener on this machine the default proxy for every address, until it is disposed.</summary>
/// <remarks>
/// The default proxy belongs to the whole process, so every test class that uses this must be in
/// <see cref="ProcessEnvironmentCollection"/>. Settings such as <c>HTTP_PROXY</c> fill it in. Unless
/// <c>NO_PROXY</c> lists them, calls to this machine use it as well.
/// </remarks>
internal sealed class DefaultProxyListener : IDisposable
{
    private readonly IWebProxy _original = HttpClient.DefaultProxy;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public DefaultProxyListener()
    {
        _listener.Start();
        HttpClient.DefaultProxy = new ProxyForEverything((IPEndPoint)_listener.LocalEndpoint);
    }

    /// <summary>Completes when something connects to the proxy. The caller disposes the connection.</summary>
    /// <param name="cancellationToken">Stops the wait.</param>
    public Task<TcpClient> AcceptAsync(CancellationToken cancellationToken) =>
        _listener.AcceptTcpClientAsync(cancellationToken).AsTask();

    /// <inheritdoc />
    public void Dispose()
    {
        HttpClient.DefaultProxy = _original;
        _listener.Dispose();
    }

    private sealed class ProxyForEverything(IPEndPoint address) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => new($"http://{address}");

        public bool IsBypassed(Uri host) => false;
    }
}
