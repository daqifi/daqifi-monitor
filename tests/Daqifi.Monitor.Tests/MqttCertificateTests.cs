using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Daqifi.Monitor.Web;
using MQTTnet;
using MQTTnet.Server;

namespace Daqifi.Monitor.Tests;

/// <summary>A broker with TLS and a certificate from a private authority, which has no list of revoked certificates.</summary>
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

    [Fact(DisplayName = "INV-138: The monitor does not ask whether a certificate was revoked, because a private authority can't answer")]
    public void Nobody_is_asked_about_a_revocation() =>
        Assert.Equal(X509RevocationMode.NoCheck, ((MqttClientTcpOptions)Settings(8883).ToOptions(isTry: false).ChannelOptions).TlsOptions.RevocationMode);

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
        return request.CreateSelfSigned(Today.AddDays(-60), Today.AddDays(60));
    }

    private static async Task<MqttServer> StartBrokerAsync(X509Certificate2 authority, string name, int daysLeft, int port)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Broker", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        using var signed = request.Create(authority, Today.AddDays(-30), Today.AddDays(daysLeft), RandomNumberGenerator.GetBytes(8));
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
