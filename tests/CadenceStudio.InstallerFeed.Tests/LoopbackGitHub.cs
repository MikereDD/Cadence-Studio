using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

/// <summary>
/// A loopback TLS server standing in for GitHub. Only name resolution and the trusted root are replaced:
/// the client still sends the production URLs, SNI and Host header and validates the certificate chain
/// and host name.
/// </summary>
internal sealed class LoopbackGitHub : IDisposable
{
    public delegate Task Responder(Stream stream, CancellationToken token);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2 _root;
    private readonly X509Certificate2 _server;
    private readonly ConcurrentDictionary<string, Responder> _routes = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> Requests { get; } = new();
    public ConcurrentQueue<string> Headers { get; } = new();
    public ConcurrentQueue<string> Dialed { get; } = new();

    public LoopbackGitHub(params string[] certificateNames)
    {
        var from = DateTimeOffset.UtcNow.AddHours(-1);
        var to = DateTimeOffset.UtcNow.AddHours(4);
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rootRequest = new CertificateRequest("CN=Cadence loopback test root", rootKey, HashAlgorithmName.SHA256);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        _root = rootRequest.CreateSelfSigned(from, to);
        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=loopback", serverKey, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        foreach (var name in certificateNames.Length > 0 ? certificateNames : ["raw.githubusercontent.com", "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com", "evil.example"])
            names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        using var issued = request.Create(_root, from, to, RandomNumberGenerator.GetBytes(8));
        using var withKey = issued.CopyWithPrivateKey(serverKey);
        // SChannel cannot use an ephemeral key; re-import gives it a temporary one, removed on dispose.
        _server = new X509Certificate2(withKey.Export(X509ContentType.Pfx));
        _listener.Start();
        _ = AcceptAsync();
    }

    public X509Certificate2 Root => _root;

    /// <summary>Points the production handler at this server.</summary>
    public SocketsHttpHandler Attach(SocketsHttpHandler handler, X509Certificate2? trust = null)
    {
        handler.UseProxy = false;
        handler.ConnectCallback = async (context, token) =>
        {
            Dialed.Enqueue(context.DnsEndPoint.Host + ":" + context.DnsEndPoint.Port);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(_listener.LocalEndpoint, token); return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        };
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(trust ?? _root);
        handler.SslOptions.CertificateChainPolicy = policy;
        return handler;
    }

    public void Route(string url, Responder responder) => _routes[url] = responder;
    public void Route(string url, byte[] body) => Route(url, Respond(200, body));

    public static Responder Respond(int status, byte[] body, string headers = "", long? contentLength = null) => async (stream, token) =>
    {
        await WriteHeadAsync(stream, status, $"Content-Length: {contentLength ?? body.Length}\r\n{headers}", token);
        await stream.WriteAsync(body, token);
    };
    /// <summary>No Content-Length: the body ends when the connection closes.</summary>
    public static Responder Unsized(byte[] body) => async (stream, token) =>
    {
        await WriteHeadAsync(stream, 200, "", token);
        await stream.WriteAsync(body, token);
    };
    public static Responder Redirect(string location, int status = 302) => Respond(status, [], location.Length == 0 ? "" : $"Location: {location}\r\n");
    /// <summary>Announces the full length, sends part of it, then goes silent until the client gives up.</summary>
    public static Responder Stall(byte[] body, int sent, Action? stalled = null) => async (stream, token) =>
    {
        await WriteHeadAsync(stream, 200, $"Content-Length: {body.Length}\r\n", token);
        await stream.WriteAsync(body.AsMemory(0, sent), token);
        await stream.FlushAsync(token);
        stalled?.Invoke();
        await Task.Delay(Timeout.Infinite, token);
    };
    public static async Task WriteHeadAsync(Stream stream, int status, string headers, CancellationToken token) =>
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Test\r\nConnection: close\r\n{headers}\r\n"), token);

    private async Task AcceptAsync()
    {
        try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)); }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
            try
            {
                var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _server }, _stop.Token);
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await tls.ReadAsync(one, _stop.Token) == 1) head.Append((char)one[0]);
                var lines = head.ToString().Split("\r\n");
                var host = lines.First(l => l.StartsWith("Host: ", StringComparison.OrdinalIgnoreCase))[6..];
                var url = "https://" + host + lines[0].Split(' ')[1];
                Requests.Enqueue(url);
                Headers.Enqueue(head.ToString());
                if (host != tls.TargetHostName) throw new InvalidOperationException("SNI and Host differ");
                await (_routes.TryGetValue(url, out var responder) ? responder : Respond(404, []))(tls, _stop.Token);
                await tls.ShutdownAsync();
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException or SocketException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _server.Dispose();
        _root.Dispose();
        _stop.Dispose();
    }
}
