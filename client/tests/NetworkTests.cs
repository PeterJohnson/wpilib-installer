using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class NetworkTests
{
    static void Require(bool value, string message)
    {
        if (!value)
        {
            throw new Exception(message);
        }
    }

    static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error is IOException or CryptographicException)
        {
            return;
        }
        throw new Exception("Invalid transport configuration was accepted");
    }

    // A real loopback TLS server, optionally behind a CONNECT proxy endpoint.
    // The proxy terminates the tunnel with the test CA, like a corporate gateway.
    sealed class Server : IAsyncDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource stop = new(TimeSpan.FromSeconds(20));
        readonly Task worker;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public int ProxyChallenges { get; private set; }
        public int AuthenticatedTunnels { get; private set; }
        public int Requests { get; private set; }
        public string Body => "authenticated transport bytes";

        public Server(
            X509Certificate2 certificate,
            bool proxy = false,
            string? authorization = null,
            int requests = 1
        )
        {
            listener.Start();
            worker = Task.Run(async () =>
            {
                while (Requests < requests && !stop.IsCancellationRequested)
                {
                    using var connection = await listener.AcceptTcpClientAsync(stop.Token);
                    using var raw = connection.GetStream();
                    if (proxy)
                    {
                        var connect = await Headers(raw, stop.Token);
                        Require(
                            connect.StartsWith("CONNECT localhost:", StringComparison.Ordinal),
                            "Proxy did not receive CONNECT for the requested origin"
                        );
                        if (
                            authorization is not null
                            && !connect.Contains(
                                "Proxy-Authorization: Basic " + authorization,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        {
                            ProxyChallenges++;
                            await raw.WriteAsync(
                                Encoding.ASCII.GetBytes(
                                    "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"fixture\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                                ),
                                stop.Token
                            );
                            continue;
                        }
                        AuthenticatedTunnels++;
                        await raw.WriteAsync(
                            Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"),
                            stop.Token
                        );
                    }
                    using var tls = new SslStream(raw);
                    try
                    {
                        await tls.AuthenticateAsServerAsync(
                            new SslServerAuthenticationOptions { ServerCertificate = certificate },
                            stop.Token
                        );
                        var request = await Headers(tls, stop.Token);
                        Require(
                            !request.Contains("Authorization:", StringComparison.OrdinalIgnoreCase),
                            "Proxy credentials leaked into the TLS origin request"
                        );
                        Requests++;
                        var bytes = Encoding.UTF8.GetBytes(Body);
                        await tls.WriteAsync(
                            Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"
                            ),
                            stop.Token
                        );
                        await tls.WriteAsync(bytes, stop.Token);
                    }
                    catch (Exception error) when (error is IOException or AuthenticationException)
                    {
                        // Negative client-verification cases close during the handshake.
                        // Preserve server diagnostics so a broken fixture cannot masquerade
                        // as a client trust-policy failure in platform CI.
                        Console.Error.WriteLine($"Loopback TLS server: {error}");
                        return;
                    }
                }
            });
        }

        static async Task<string> Headers(Stream stream, CancellationToken token)
        {
            var buffer = new byte[1];
            var text = new StringBuilder();
            while (text.Length < 16384)
            {
                if (await stream.ReadAsync(buffer, token) == 0)
                {
                    throw new IOException("Incomplete request");
                }
                text.Append((char)buffer[0]);
                if (
                    text.Length >= 4
                    && text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)
                )
                {
                    return text.ToString();
                }
            }
            throw new IOException("Request headers exceeded test bound");
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try
            {
                await worker;
            }
            catch (OperationCanceledException) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
            stop.Dispose();
        }
    }

    static X509Certificate2 Leaf(
        X509Certificate2 root,
        string host,
        bool expired = false,
        bool clientOnly = false
    )
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=" + host,
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        );
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true)
        );
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection
                {
                    new Oid(clientOnly ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1"),
                },
                true
            )
        );
        using var certificate = request.Create(
            root,
            DateTimeOffset.UtcNow.AddDays(-2),
            DateTimeOffset.UtcNow.AddHours(expired ? -1 : 4),
            RandomNumberGenerator.GetBytes(16)
        );
        var withKey = certificate.CopyWithPrivateKey(key);
        if (!OperatingSystem.IsWindows())
        {
            return withKey;
        }
        // Schannel cannot serve an ephemeral RSA key. Reimport this disposable
        // test leaf through the default key set; disposing it deletes that key.
        // This does not add the certificate or root to any trusted store.
        // https://learn.microsoft.com/dotnet/core/extensions/sslstream-troubleshooting#handshake-failed-with-ephemeral-keys
        using (withKey)
        {
            var pfx = withKey.Export(X509ContentType.Pkcs12);
            try
            {
                return X509CertificateLoader.LoadPkcs12(pfx, null);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }
    }

    public static async Task Run()
    {
        using var work = new Workspace();
        var settings = Path.Combine(work.Path, "network.json");
        var ca = Path.Combine(work.Path, "ca.pem");
        using var key = RSA.Create(2048);
        var authority = new CertificateRequest(
            "CN=Disposable network test root",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        );
        authority.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(true, false, 0, true)
        );
        authority.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true)
        );
        using var root = authority.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-30),
            DateTimeOffset.UtcNow.AddDays(30)
        );
        File.WriteAllText(ca, root.ExportCertificatePem());
        using var valid = Leaf(root, "localhost");
        using var wrongHost = Leaf(root, "wrong.example.test");
        using var expired = Leaf(root, "localhost", expired: true);
        using var clientOnly = Leaf(root, "localhost", clientOnly: true);
        var options = new NetworkOptions { ProxyMode = "direct", ExtraCaFile = ca };
        options.Save(settings);
        Require(NetworkOptions.Load(settings) == options, "Network settings did not round-trip");
        Reject(() => NetworkOptions.Load(Path.Combine(work.Path, "missing.json")));
        Reject(() => (options with { ProxyMode = "disabled-tls" }).Validate());
        foreach (
            var proxy in new[]
            {
                "http://user:password@localhost:1234",
                "http://localhost/path",
                "http://localhost?password=secret",
                "file:///tmp/proxy",
                "localhost:1234",
            }
        )
        {
            Reject(() => new NetworkOptions { ProxyMode = "manual", ProxyUrl = proxy }.Validate());
        }
        File.WriteAllText(
            settings,
            "{\"schema\":1,\"proxy_mode\":\"direct\",\"skip_tls_checks\":true}"
        );
        Reject(() => NetworkOptions.Load(settings));
        options.Save(settings);
        NetworkTransport.Initialize(settings);
        try
        {
            // A private CA is never accepted by the default system trust policy.
            await using (var server = new Server(valid))
            {
                NetworkTransport.Configure(
                    new NetworkOptions { ProxyMode = "direct" },
                    null,
                    false
                );
                await RejectTls(server.Port);
            }
            NetworkTransport.Configure(options, null, false);
            await using (var server = new Server(valid, requests: 2))
            {
                var url = new Uri($"https://localhost:{server.Port}/file");
                Require(
                    await NetworkTransport.Metadata.GetStringAsync(url) == server.Body,
                    "Metadata TLS policy failed"
                );
                var bytes = Encoding.UTF8.GetBytes(server.Body);
                var file = Path.Combine(work.Path, "payload");
                await VerifiedDownloads.Fetch(
                    NetworkTransport.Payloads,
                    url,
                    new JsonObject
                    {
                        ["size"] = (long)bytes.Length,
                        ["sha256"] = Storage.Hash(bytes),
                    },
                    file
                );
                Require(
                    File.ReadAllBytes(file).SequenceEqual(bytes),
                    "Payload did not use the same TLS trust"
                );
            }
            foreach (var certificate in new[] { wrongHost, expired, clientOnly })
            {
                await using var server = new Server(certificate);
                await RejectTls(server.Port);
            }
            const string user = "fixture-user",
                password = "fixture-password-never-saved";
            var authorization = Convert.ToBase64String(
                Encoding.UTF8.GetBytes(user + ":" + password)
            );
            await using (
                var proxy = new Server(
                    valid,
                    proxy: true,
                    authorization: authorization,
                    requests: 2
                )
            )
            {
                var proxied = options with
                {
                    ProxyMode = "manual",
                    ProxyUrl = $"http://127.0.0.1:{proxy.Port}",
                };
                NetworkTransport.Configure(proxied, new NetworkCredential(user, password), true);
                // This port has no origin server. Success requires the CONNECT route.
                var url = new Uri("https://localhost:1/file");
                Require(
                    await NetworkTransport.Metadata.GetStringAsync(url) == proxy.Body,
                    "Metadata bypassed the configured proxy"
                );
                Require(
                    await NetworkTransport.Payloads.GetStringAsync(url) == proxy.Body,
                    "Payload bypassed the configured proxy"
                );
                Require(
                    proxy.ProxyChallenges > 0 && proxy.AuthenticatedTunnels == 2,
                    "Proxy authentication was not exercised"
                );
                var saved = File.ReadAllText(settings);
                Require(
                    !saved.Contains(password) && !saved.Contains(user),
                    "Proxy credentials were persisted"
                );
            }
            File.WriteAllText(ca, valid.ExportCertificatePem());
            Reject(() => NetworkTransport.Configure(options, null, false));
            File.WriteAllText(ca, root.ExportCertificatePem() + key.ExportPkcs8PrivateKeyPem());
            Reject(() => NetworkTransport.Configure(options, null, false));
            File.WriteAllText(ca, "not a certificate");
            Reject(() => NetworkTransport.Configure(options, null, false));
        }
        finally
        {
            NetworkTransport.Initialize();
        }
        Console.WriteLine(
            "Passed real TLS trust/hostname/expiry/usage checks and authenticated proxy isolation for metadata and payloads"
        );
    }

    static async Task RejectTls(int port)
    {
        try
        {
            await NetworkTransport.Metadata.GetStringAsync($"https://localhost:{port}/file");
        }
        catch (HttpRequestException error)
            when (error.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            Require(
                OperationFailure
                    .Summary(error, false)
                    .StartsWith("TLS certificate validation failed"),
                "TLS failure lost actionable guidance"
            );
            return;
        }
        throw new Exception("Invalid TLS peer was accepted or reported as a different failure");
    }
}
