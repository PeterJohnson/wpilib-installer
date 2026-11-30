using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Wpilib.Installer;

/// <summary>
/// One transport policy for TUF metadata and authenticated payload downloads.
/// Configure only while the application is idle; existing operations must finish
/// before their connection pools or in-memory proxy credentials are replaced.
/// </summary>
public static class NetworkTransport
{
    static readonly object Gate = new();
    static Session? current;
    static NetworkSnapshot? imported;
    static string? configuredPath;
    static string? proxyUsername;
    static string? passwordVariable;

    public static string SettingsPath =>
        Path.GetFullPath(
            imported?.SettingsPath
                ?? configuredPath
                ?? Environment.GetEnvironmentVariable("WPILIB_NETWORK_CONFIG")
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WPILib",
                    "installer",
                    "network.json"
                )
        );

    public static void Initialize(
        string? path = null,
        string? username = null,
        string? passwordEnvironment = null
    )
    {
        lock (Gate)
        {
            current?.Dispose();
            current = null;
            imported = null;
            configuredPath = path;
            proxyUsername = username;
            passwordVariable = passwordEnvironment;
        }
    }

    // Snapshot capture deliberately performs no file reads, TLS initialization or
    // credential validation. Invalid/missing network settings cannot block offline work.
    internal static NetworkSnapshot ExportForCoordinator()
    {
        lock (Gate)
        {
            if (current is null && imported is not null)
            {
                return imported;
            }
            return new NetworkSnapshot
            {
                SettingsPath = SettingsPath,
                SettingsOptional =
                    configuredPath is null
                    && Environment.GetEnvironmentVariable("WPILIB_NETWORK_CONFIG") is null,
                Options = current?.Options,
                PublicRoots = current?.PublicRoots,
                Username = current is not null
                    ? current.Credentials?.UserName
                    : proxyUsername ?? Environment.GetEnvironmentVariable("WPILIB_PROXY_USER"),
                Password = current is not null
                    ? current.Credentials?.Password
                    : Environment.GetEnvironmentVariable(
                        passwordVariable ?? "WPILIB_PROXY_PASSWORD"
                    ),
                PasswordRequired = current is null && passwordVariable is not null,
            };
        }
    }

    internal static void ImportForCoordinator(NetworkSnapshot snapshot)
    {
        lock (Gate)
        {
            current?.Dispose();
            current = null;
            imported = snapshot;
        }
    }

    internal static void RemoveCredentialEnvironment(System.Diagnostics.ProcessStartInfo start)
    {
        start.Environment.Remove("WPILIB_PROXY_PASSWORD");
        if (passwordVariable is not null)
        {
            start.Environment.Remove(passwordVariable);
        }
    }

    static NetworkCredential? EnvironmentCredentials()
    {
        if (imported is not null)
        {
            return imported.Credentials();
        }
        var user = proxyUsername ?? Environment.GetEnvironmentVariable("WPILIB_PROXY_USER");
        var password = Environment.GetEnvironmentVariable(
            passwordVariable ?? "WPILIB_PROXY_PASSWORD"
        );
        Archive.Require(
            passwordVariable is null || password is not null,
            "The proxy password environment variable is not set"
        );
        Archive.Require(
            password is null || !string.IsNullOrEmpty(user),
            "A proxy password requires a proxy username"
        );
        return string.IsNullOrEmpty(user) ? null : new NetworkCredential(user, password ?? "");
    }

    static NetworkOptions LoadOptions() =>
        imported is not null
            ? imported.Options
                ?? NetworkOptions.Load(imported.SettingsPath, imported.SettingsOptional)
            : NetworkOptions.Load(
                SettingsPath,
                optional: configuredPath is null
                    && Environment.GetEnvironmentVariable("WPILIB_NETWORK_CONFIG") is null
            );

    // Reading editable settings does not load CA files or create network clients.
    // A missing CA file must not prevent opening the dialog to correct its path.
    public static NetworkOptions EditableOptions
    {
        get
        {
            lock (Gate)
            {
                return current?.Options ?? LoadOptions();
            }
        }
    }

    public static NetworkCredential? EditableCredentials
    {
        get
        {
            lock (Gate)
            {
                var credentials = current?.Credentials ?? EnvironmentCredentials();
                return credentials is null
                    ? null
                    : new NetworkCredential(credentials.UserName, credentials.Password);
            }
        }
    }

    public static void Configure(NetworkOptions options, NetworkCredential? credentials, bool save)
    {
        // Validate everything before replacing either saved settings or live pools.
        var next = new Session(options, credentials);
        try
        {
            if (save)
            {
                options.Save(SettingsPath);
            }
            lock (Gate)
            {
                var previous = current;
                current = next;
                previous?.Dispose();
            }
        }
        catch
        {
            next.Dispose();
            throw;
        }
    }

    static Session Current
    {
        get
        {
            lock (Gate)
            {
                return current ??= new Session(
                    LoadOptions(),
                    EnvironmentCredentials(),
                    imported?.PublicRoots
                );
            }
        }
    }

    internal static HttpClient Metadata => Current.Metadata;
    internal static HttpClient Payloads => Current.Payloads;

    sealed class Session : IDisposable
    {
        readonly X509Certificate2Collection roots = [];
        public NetworkOptions Options { get; }
        public NetworkCredential? Credentials { get; }
        public HttpClient Metadata { get; }
        public HttpClient Payloads { get; }

        public string? PublicRoots =>
            roots.Count == 0
                ? null
                : string.Join(
                    "\n",
                    roots.Select(certificate => certificate.ExportCertificatePem())
                );

        public Session(
            NetworkOptions options,
            NetworkCredential? credentials,
            string? publicRoots = null
        )
        {
            var proxy = options.Validate();
            Archive.Require(
                credentials is null || options.ProxyMode == "manual",
                "Session proxy credentials require a manual proxy"
            );
            Options = options;
            Credentials = credentials is null
                ? null
                : new NetworkCredential(credentials.UserName, credentials.Password);
            try
            {
                if (!string.IsNullOrEmpty(options.ExtraCaFile))
                {
                    LoadRoots(options.ExtraCaFile, publicRoots);
                }
                Metadata = Client(proxy, TimeSpan.FromSeconds(30));
                Payloads = Client(proxy, Timeout.InfiniteTimeSpan);
            }
            catch
            {
                foreach (var certificate in roots)
                {
                    certificate.Dispose();
                }
                throw;
            }
        }

        void LoadRoots(string path, string? publicRoots)
        {
            var pem = publicRoots
                ?? new UTF8Encoding(false, true).GetString(
                    Storage.ReadBounded(path, 1024 * 1024, "additional root CA file")
                );
            Archive.Require(
                !pem.Contains("PRIVATE KEY", StringComparison.Ordinal),
                "Choose a public root CA certificate file, without private keys"
            );
            roots.ImportFromPem(pem);
            Archive.Require(
                roots.Count is > 0 and <= 32,
                "Choose a PEM file containing between 1 and 32 public root CA certificates"
            );
            foreach (var certificate in roots)
            {
                Archive.Require(
                    certificate
                        .Extensions.OfType<X509BasicConstraintsExtension>()
                        .Any(e => e.CertificateAuthority)
                        && certificate.SubjectName.RawData.SequenceEqual(
                            certificate.IssuerName.RawData
                        ),
                    "Additional TLS trust requires root CA certificates, not server or intermediate certificates"
                );
                Archive.Require(
                    certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow
                        && certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow,
                    "An additional root CA certificate is not currently valid"
                );
            }
        }

        HttpClient Client(Uri? proxy, TimeSpan timeout)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                UseProxy = Options.ProxyMode != "direct",
            };
            if (proxy is not null)
            {
                handler.Proxy = new WebProxy(proxy) { Credentials = Credentials };
            }
            if (roots.Count > 0)
            {
                handler.SslOptions.RemoteCertificateValidationCallback = ValidateCertificate;
            }
            return new HttpClient(handler) { Timeout = timeout };
        }

        bool ValidateCertificate(
            object _,
            X509Certificate? certificate,
            X509Chain? chain,
            SslPolicyErrors errors
        )
        {
            if (errors == SslPolicyErrors.None)
            {
                return true;
            }
            // System-valid certificates retain normal OS trust. Custom roots may
            // resolve only an unknown issuer: never override a hostname mismatch,
            // expiry, invalid usage, revoked certificate or another policy failure.
            if (
                errors != SslPolicyErrors.RemoteCertificateChainErrors
                || certificate is null
                || chain is null
                || chain.ChainStatus.Any(s =>
                    (
                        s.Status
                        & ~(X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)
                    ) != 0
                )
            )
            {
                return false;
            }
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.CustomTrustStore.AddRange(roots);
            custom.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            custom.ChainPolicy.RevocationMode = chain.ChainPolicy.RevocationMode;
            custom.ChainPolicy.RevocationFlag = chain.ChainPolicy.RevocationFlag;
            custom.ChainPolicy.DisableCertificateDownloads = true;
            custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS server authentication.
            foreach (var element in chain.ChainElements.Cast<X509ChainElement>().Skip(1))
            {
                custom.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
            return custom.Build(leaf);
        }

        public void Dispose()
        {
            Metadata.Dispose();
            Payloads.Dispose();
            foreach (var certificate in roots)
            {
                certificate.Dispose();
            }
        }
    }
}
