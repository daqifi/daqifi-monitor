using System.Net.Sockets;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using MQTTnet;
using MQTTnet.Server;

namespace Daqifi.Monitor.Tests;

/// <summary>A broker with TLS and a certificate from a private authority.</summary>
public sealed class MqttCertificateTests
{
    private static readonly DateTimeOffset Today = DateTimeOffset.UtcNow;

    [Theory(DisplayName = "INV-138: With TLS, a broker needs a valid certificate for its name, from an authority that the computer trusts")]
    [InlineData("localhost", 30, true, true)]
    [InlineData("other.example", 30, true, false)]
    [InlineData("localhost", -1, true, false)]
    [InlineData("localhost", 30, false, false)]
    public async Task A_certificate_has_to_be_valid(string name, int daysLeft, bool isTrusted, bool isAccepted)
    {
        using var authority = CreateAuthority();
        using var other = CreateAuthority();
        var port = ValuesTests.FreePort();
        using var broker = await StartBrokerAsync(authority, name, daysLeft, port);
        var options = Settings(port).ToOptions(isTry: true);
        // In place of the list of authorities of this computer, which a test can't change.
        ((MqttClientTcpOptions)options.ChannelOptions).TlsOptions.TrustChain = [isTrusted ? authority : other];
        using var client = new MqttClientFactory().CreateMqttClient();

        var fault = await Record.ExceptionAsync(() => client.ConnectAsync(options));

        Assert.Equal(isAccepted, client.IsConnected);
        if (!isAccepted)
        {
            Assert.IsType<AuthenticationException>(fault?.InnerException);
        }
    }

    [Theory(DisplayName = "INV-138: A port that says nothing is a question of TLS, and the message says so")]
    [InlineData("mqtts", "with TLS")]
    [InlineData("mqtt", "without TLS")]
    public async Task A_port_that_says_nothing_is_named(string scheme, string advice)
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var settings = new MqttSettings($"{scheme}://localhost:{((IPEndPoint)silent.LocalEndpoint).Port}", null, null, "a") { ConnectLimit = TimeSpan.FromSeconds(1) };
        using var client = new MqttClientFactory().CreateMqttClient();

        var fault = await Assert.ThrowsAsync<MonitorException>(() => settings.ConnectAsync(client, isTry: true, default));

        Assert.Contains("gave no answer", fault.Message);
        Assert.Contains(advice, fault.Message);
    }

    [LinuxTheory(DisplayName = "INV-138: A certificate that its authority has revoked is refused, and one that it has not is accepted")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_revoked_certificate_is_refused(bool isRevoked)
    {
        using var authority = CreateAuthority();
        byte[] list = [];
        await using var site = WebApplication.CreateSlimBuilder().Build();
        site.Urls.Add("http://127.0.0.1:0");
        site.MapGet("/list.crl", () => Results.Bytes(list));
        await site.StartAsync();
        var port = ValuesTests.FreePort();
        byte[] serial = [1, .. RandomNumberGenerator.GetBytes(8)];
        using var broker = await StartBrokerAsync(authority, "localhost", 30, port, serial, $"{site.Urls.First()}/list.crl");
        var revoked = new CertificateRevocationListBuilder();
        if (isRevoked)
        {
            revoked.AddEntry(serial, Today.AddDays(-1));
        }

        list = revoked.Build(authority, 1, Today.AddDays(10), HashAlgorithmName.SHA256, thisUpdate: Today.AddDays(-1));
        var options = Settings(port).ToOptions(isTry: false);
        ((MqttClientTcpOptions)options.ChannelOptions).TlsOptions.TrustChain = [authority];
        using var client = new MqttClientFactory().CreateMqttClient();

        var fault = await Record.ExceptionAsync(() => client.ConnectAsync(options));

        Assert.Equal(!isRevoked, client.IsConnected);
        if (isRevoked)
        {
            Assert.IsType<AuthenticationException>(fault?.InnerException);
        }
    }

    [Theory(DisplayName = "INV-138: Only a missing answer about a revocation is no fault of a certificate")]
    [InlineData(SslPolicyErrors.None, true)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, true, X509ChainStatusFlags.RevocationStatusUnknown)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, true, X509ChainStatusFlags.RevocationStatusUnknown, X509ChainStatusFlags.OfflineRevocation)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false, X509ChainStatusFlags.Revoked)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false, X509ChainStatusFlags.RevocationStatusUnknown, X509ChainStatusFlags.Revoked)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false, X509ChainStatusFlags.OfflineRevocation | X509ChainStatusFlags.Revoked)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false, X509ChainStatusFlags.RevocationStatusUnknown, X509ChainStatusFlags.UntrustedRoot)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false, X509ChainStatusFlags.RevocationStatusUnknown, X509ChainStatusFlags.NotTimeValid)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch, false, X509ChainStatusFlags.RevocationStatusUnknown)]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable, false)]
    public void Only_a_missing_answer_is_no_fault(SslPolicyErrors errors, bool isAccepted, params X509ChainStatusFlags[] chain) =>
        Assert.Equal(isAccepted, MqttSettings.IsAccepted(errors, [.. chain.Select(s => new X509ChainStatus { Status = s })]));

    [Fact(DisplayName = "INV-138: A certificate that is not accepted is named as the reason")]
    public async Task The_reason_names_the_certificate()
    {
        using var authority = CreateAuthority();
        var port = ValuesTests.FreePort();
        using var broker = await StartBrokerAsync(authority, "localhost", 30, port);
        using var client = new MqttClientFactory().CreateMqttClient();

        var fault = await Assert.ThrowsAsync<MonitorException>(() => Settings(port).ConnectAsync(client, isTry: true, default));

        Assert.Contains($"The certificate of localhost:{port} is not accepted", fault.Message);
    }

    private static MqttSettings Settings(int port) => new($"mqtts://localhost:{port}", null, null, "a1");

    private static X509Certificate2 CreateAuthority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=Plant {Guid.NewGuid():N}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(Today.AddDays(-60), Today.AddDays(60));
    }

    private static async Task<MqttServer> StartBrokerAsync(
        X509Certificate2 authority, string name, int daysLeft, int port, byte[]? serial = null, string? listOfRevoked = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Broker", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        if (listOfRevoked is not null)
        {
            request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([listOfRevoked]));
        }

        using var signed = request.Create(authority, Today.AddDays(-30), Today.AddDays(daysLeft), serial ?? RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);
        // Windows can't use a key that is only in memory. The broker keeps the certificate until the test ends.
        var certificate = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
        var factory = new MqttServerFactory();
        var broker = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
            .WithoutDefaultEndpoint().WithEncryptedEndpoint().WithEncryptedEndpointPort(port)
            .WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback).WithEncryptedEndpointBoundIPV6Address(IPAddress.None)
            .WithEncryptionCertificate(certificate).Build());
        await broker.StartAsync();
        return broker;
    }
}

/// <summary>Each system asks for a list of revoked certificates in its own way. Only on Linux does a test control it.</summary>
internal sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute() => Skip = OperatingSystem.IsLinux() ? null : "Only on Linux does a test control the list of revoked certificates.";
}
