using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Identity;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using StatusCodes = Opc.Ua.StatusCodes;

namespace Daqifi.Monitor.Web;

/// <summary>The same certificate in the two ways in which programs show it.</summary>
public sealed record OpcFingerprint(string Sha256, string Sha1);

/// <summary>A running OPC UA server. Each program needs the name and the password, and each message is encrypted.</summary>
internal sealed class OpcServer : IAsyncDisposable
{
    // Nobody renews it, and a program has to trust a new one by hand.
    private const ushort MonthsOfCertificate = 240;

    private readonly ApplicationInstance _application;
    private readonly BoardServer _server;

    private OpcServer(ApplicationInstance application, BoardServer server) => (_application, _server) = (application, server);

    /// <summary>The addresses of this computer that the server names in its answers.</summary>
    public required IReadOnlyCollection<string> Addresses { get; init; }

    /// <summary>What a person compares before they trust the certificate in another program.</summary>
    public OpcFingerprint? Fingerprint { get; private set; }

    /// <param name="keys">The folder of the certificate and its private key.</param>
    public static async Task<OpcServer> StartAsync(OpcSettings settings, string keys, IReadOnlyCollection<string> addresses, Fleet fleet, Func<string, bool> isPassword, ILoggerFactory logs, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(keys, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var host = Dns.GetHostName();
        var telemetry = new Telemetry(logs);
        var application = new ApplicationInstance(telemetry) { ApplicationName = "DAQiFi Monitor", ApplicationType = ApplicationType.Server };
        var server = new BoardServer(telemetry, fleet, isPassword);
        var opened = new OpcServer(application, server) { Addresses = addresses };
        try
        {
            using var certificate = await GetCertificateAsync(keys, [host, "localhost", "127.0.0.1", .. addresses], telemetry, ct);
            opened.Fingerprint = new OpcFingerprint(Convert.ToHexString(SHA256.HashData(certificate.RawData)), certificate.Thumbprint);

            // The answer to a program names the address that it used. The name of this computer alone works only where a name server knows it.
            await application
                .Build(X509Utils.GetApplicationUrisFromCertificate(certificate)[0], "https://github.com/daqifi/daqifi-monitor")
                .AsServer(
                    [$"opc.tcp://{(settings.ForOthers ? host : "127.0.0.1")}:{settings.Port}"],
                    [.. addresses.Append("localhost").Select(a => $"opc.tcp://{a}:{settings.Port}")])
                .AddSignAndEncryptPolicies()
                .AddUserTokenPolicy(UserTokenType.UserName)
                .SetDiagnosticsEnabled(false)
                .AddSecurityConfiguration(
                    [
                        new CertificateIdentifier
                        {
                            StoreType = CertificateStoreType.Directory,
                            StorePath = Path.Combine(keys, "own"),
                            Thumbprint = certificate.Thumbprint,
                            CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType,
                        },
                    ],
                    keys)
                .SetAutoAcceptUntrustedCertificates(true)
                .CreateAsync(ct);
            await application.StartAsync(server, ct);
            return opened;
        }
        catch
        {
            await opened.DisposeAsync();
            throw;
        }
    }

    public Task UpdateAsync(CancellationToken ct) => _server.Nodes?.UpdateAsync(ct) ?? Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync(CancellationToken.None);
        await _application.DisposeAsync();
        await _server.DisposeAsync();
    }

    /// <summary>
    /// Makes the certificate once and then keeps it, also when this computer gets another name or address: a person has to
    /// trust each new one in each program.
    /// </summary>
    private static async Task<Certificate> GetCertificateAsync(string keys, string[] names, ITelemetryContext telemetry, CancellationToken ct)
    {
        using var store = new DirectoryCertificateStore(telemetry);
        store.Open(Path.Combine(keys, "own"), noPrivateKeys: false);
        foreach (var known in await store.EnumerateAsync(ct))
        {
            if (known.NotAfter > DateTime.Now && X509Utils.GetApplicationUrisFromCertificate(known).Count > 0
                && await store.LoadPrivateKeyAsync(known.Thumbprint, known.Subject, null, ObjectTypeIds.RsaSha256ApplicationCertificateType, [], ct) is { } usable)
            {
                return usable;
            }
        }

        var made = DefaultCertificateFactory.Instance
            .CreateApplicationCertificate(
                $"urn:daqifi-monitor:{Guid.NewGuid():N}", "DAQiFi Monitor", $"CN=DAQiFi Monitor, O=DAQiFi, DC={names[0]}", names)
            .SetLifeTime(MonthsOfCertificate)
            .SetRSAKeySize(2048)
            .CreateForRSA();
        await store.AddAsync(made, [], ct);
        return made;
    }

    public static IReadOnlyCollection<string> AddressesOfThisComputer() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(a => a.Address)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
        .Select(a => a.ToString()).Distinct().ToList();

    private sealed class Telemetry(ILoggerFactory logs) : TelemetryContextBase(logs);

    private sealed class BoardServer : StandardServer, IAsyncNodeManagerFactory
    {
        private readonly Fleet _fleet;
        private readonly Func<string, bool> _isPassword;

        public BoardServer(ITelemetryContext telemetry, Fleet fleet, Func<string, bool> isPassword)
            : base(telemetry)
        {
            (_fleet, _isPassword) = (fleet, isPassword);
            AddNodeManager(this);
        }

        public OpcNodes? Nodes { get; private set; }

        public ArrayOf<string> NamespacesUris => [OpcNodes.Namespace];

        public ValueTask<IAsyncNodeManager> CreateAsync(IServerInternal server, ApplicationConfiguration configuration, CancellationToken cancellationToken = default) =>
            new(Nodes = new OpcNodes(server, configuration, _fleet));

        protected override ValueTask OnNodeManagerStartedAsync(IServerInternal server, CancellationToken cancellationToken = default)
        {
            server.IdentityRegistry.Register(new PasswordCheck(_isPassword));
            return base.OnNodeManagerStartedAsync(server, cancellationToken);
        }

        protected override ServerProperties LoadServerProperties() => new()
        {
            ManufacturerName = "DAQiFi",
            ProductName = "DAQiFi Monitor",
            ProductUri = "https://github.com/daqifi/daqifi-monitor",
            SoftwareVersion = typeof(OpcServer).Assembly.GetName().Version!.ToString(3),
        };
    }

    private sealed class PasswordCheck(Func<string, bool> isPassword) : IUserTokenAuthenticator
    {
        public UserTokenType TokenType => UserTokenType.UserName;

        public string? IssuedTokenProfileUri => null;

        public ValueTask<AuthenticationResult> AuthenticateAsync(AuthenticationContext context, CancellationToken ct = default) => new(
            context.TokenHandler is UserNameIdentityTokenHandler { UserName: OpcDesk.User } token
                && isPassword(Encoding.UTF8.GetString(token.DecryptedPassword ?? []))
                ? AuthenticationResult.Accept(new UserIdentity(token))
                : AuthenticationResult.Reject(new ServiceResult(StatusCodes.BadUserAccessDenied)));
    }
}
