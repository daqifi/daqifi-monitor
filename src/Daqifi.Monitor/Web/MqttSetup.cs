using System.Globalization;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace Daqifi.Monitor.Web;

/// <summary>The broker that gets the state of the boards.</summary>
/// <param name="Id">Tells this monitor from another one at the same broker. It stays the same for the same broker.</param>
/// <param name="IsLeaving">The owner wants no MQTT any more, and the broker still has the boards.</param>
/// <param name="IsVersion5">
/// The broker knows version 5, in which it says when it refuses a message. In version 3.1.1 it can't, and everything looks fine here.
/// </param>
/// <param name="HasHomeAssistant">False if the broker refused the messages for Home Assistant in the setup. Then none go there.</param>
public sealed record MqttSettings(
    string Address, string? User, string? Password, string Id, bool IsLeaving = false, bool IsVersion5 = false, bool HasHomeAssistant = true)
{
    public const string HomeAssistant = "homeassistant";

    /// <summary>False for a file that somebody changed by hand, or that is broken. It must not end the monitor.</summary>
    [JsonIgnore]
    public bool IsUsable => IsAddress(Address) && !string.IsNullOrEmpty(Id) && Id.All(char.IsAsciiLetterOrDigit);

    [JsonIgnore]
    public string Topic => $"daqifi-monitor/{Id}";

    /// <summary>Whether the monitor runs. The broker itself changes it when the connection is lost.</summary>
    [JsonIgnore]
    public string StatusTopic => $"{Topic}/status";

    private bool IsSecure => new Uri(Address).Scheme == "mqtts";

    public static bool IsAddress(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "mqtt" or "mqtts"
        && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.PathAndQuery is "" or "/";

    [JsonIgnore]
    public string Host => string.Create(CultureInfo.InvariantCulture, $"{new Uri(Address).Host}:{Port}");

    private int Port => new Uri(Address) is { Port: > 0 and var port } ? port : IsSecure ? 8883 : 1883;

    public string BoardTopic(int board) => string.Create(CultureInfo.InvariantCulture, $"{Topic}/board/{board}");

    public string DiscoveryTopic(int board) => string.Create(CultureInfo.InvariantCulture, $"{HomeAssistant}/device/daqifi_{Id}_{board}/config");

    /// <param name="isTry">A short visit of the setup, beside a monitor that runs. A second client of the same name would end its connection.</param>
    public MqttClientOptions ToOptions(bool isTry)
    {
        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(new Uri(Address).Host, Port)
            .WithProtocolVersion(IsVersion5 ? MqttProtocolVersion.V500 : MqttProtocolVersion.V311)
            .WithClientId($"daqifi-monitor-{Id}{(isTry ? "-setup" : "")}")
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithTlsOptions(o => o.UseTls(IsSecure)
                .WithRevocationMode(X509RevocationMode.Online)
                .WithCertificateValidationHandler(c => IsAccepted(c.SslPolicyErrors, c.Chain?.ChainStatus ?? [])));
        if (!string.IsNullOrEmpty(User))
        {
            options.WithCredentials(User, Password ?? "");
        }

        if (!isTry)
        {
            options.WithWillTopic(StatusTopic).WithWillPayload("offline").WithWillRetain().WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        }

        return options.Build();
    }

    /// <summary>
    /// Whether the certificate of the broker is good. A private authority often has no place to ask whether a certificate was
    /// revoked, so an unknown answer to that one question is no fault. A revoked certificate is refused, like any other fault.
    /// </summary>
    internal static bool IsAccepted(SslPolicyErrors errors, IReadOnlyCollection<X509ChainStatus> chain) => errors switch
    {
        SslPolicyErrors.None => true,
        SslPolicyErrors.RemoteCertificateChainErrors => chain.Count > 0 && chain.All(s => (s.Status & ~NobodyKnows) == 0),
        _ => false,
    };

    /// <summary>In a network without the internet, the question whether a certificate was revoked can take 15 seconds.</summary>
    internal TimeSpan ConnectLimit { get; init; } = TimeSpan.FromSeconds(30);

    private const X509ChainStatusFlags NobodyKnows = X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;

    /// <summary>Connects, or says why not in words for the owner.</summary>
    public async Task ConnectAsync(IMqttClient client, bool isTry, CancellationToken ct)
    {
        MqttClientConnectResult? answer;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ConnectLimit);
        try
        {
            answer = await client.ConnectAsync(ToOptions(isTry), limit.Token);
        }
        catch (Exception e) when (e is MqttCommunicationException or OperationCanceledException or AuthenticationException && !ct.IsCancellationRequested)
        {
            throw new MonitorException((e as AuthenticationException ?? e.InnerException) is AuthenticationException
                ? $"The certificate of {Host} is not accepted. Check that this computer trusts the authority that signed it, that it is for the name {new Uri(Address).Host}, and that it has not expired or been revoked."
                : limit.IsCancellationRequested
                ? string.Create(CultureInfo.InvariantCulture, $"{Host} gave no answer for {ConnectLimit.TotalSeconds:0} seconds. Check that the broker uses this port {(IsSecure ? "with" : "without")} TLS.")
                : $"{Host} can't be reached. {(e.InnerException ?? e).Message}");
        }

        if (answer.ResultCode != MqttClientConnectResultCode.Success)
        {
            throw new MonitorException(answer.ResultCode is MqttClientConnectResultCode.NotAuthorized or MqttClientConnectResultCode.BadUserNameOrPassword
                ? "The broker does not accept the name and the password."
                : $"The broker refused the connection: {answer.ResultCode}.");
        }
    }

    /// <summary>Returns false if the broker refuses the message. A broker without version 5 can't say so.</summary>
    public static async Task<bool> TrySendAsync(IMqttClient client, string topic, string content, bool isKept, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        return (await client.PublishStringAsync(topic, content, MqttQualityOfServiceLevel.AtLeastOnce, isKept, limit.Token)).IsSuccess;
    }

    /// <summary>Sends a message, or says what the owner has to allow.</summary>
    public async Task SendAsync(IMqttClient client, string topic, string content, bool isKept, CancellationToken ct)
    {
        if (!await TrySendAsync(client, topic, content, isKept, ct))
        {
            throw new MonitorException($"{Host} accepts the name and the password, but refuses the messages. Allow this user to write to daqifi-monitor/#, and for Home Assistant also to {HomeAssistant}/#.");
        }
    }
}

/// <summary>Asks for the broker on the command line, like for InfluxDB.</summary>
public static class MqttSetup
{
    public static string SettingsPath(MonitorOptions options) => Path.Combine(options.Folder, "mqtt.json");

    public static async Task RunAsync(MonitorOptions options, TextReader input, TextWriter output)
    {
        string Ask(string question)
        {
            output.Write(question);
            return input.ReadLine()?.Trim() ?? "";
        }

        MqttSettings? before = null;
        try
        {
            before = PrivateFile.Read<MqttSettings>(SettingsPath(options)) is { IsUsable: true } saved ? saved : null;
        }
        catch (System.Text.Json.JsonException)
        {
            // The new settings take its place.
        }

        var address = Ask("Address of the MQTT broker, for example mqtt://homeassistant.local:1883, or mqtts:// with TLS (empty to send nothing): ");
        if (address.Length == 0)
        {
            if (before is null)
            {
                File.Delete(SettingsPath(options));
            }
            else
            {
                PrivateFile.Write(SettingsPath(options), before with { IsLeaving = true });
            }

            output.WriteLine("\nAt its next start, the monitor takes its boards out of the broker and of Home Assistant. Then it sends nothing there.");
            return;
        }

        if (!MqttSettings.IsAddress(address))
        {
            throw new MonitorException("The address has to look like mqtt://name:1883 or mqtts://name:8883, without a user name in it.");
        }

        var uri = new Uri(address);
        if (uri.Scheme == "mqtt" && !uri.IsLoopback)
        {
            output.WriteLine("This address has no TLS. The password and the values cross the network without encryption.");
        }

        var user = Ask("User name (empty for none): ");
        var password = user.Length == 0 ? null : Ask("Password: ");
        var settings = new MqttSettings(
            address,
            user.Length == 0 ? null : user,
            password,
            before is not null && before.Address == address ? before.Id : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)));
        try
        {
            using (var client = new MqttClientFactory().CreateMqttClient())
            {
                await settings.ConnectAsync(client, isTry: true, default);
                await client.DisconnectAsync();
            }

            settings = await TryVersion5Async(settings);
        }
        catch (MonitorException e)
        {
            throw new MonitorException($"{e.Message} Nothing was changed.");
        }

        PrivateFile.Write(SettingsPath(options), settings);
        output.WriteLine($"\nThe broker accepts the monitor. From its next start, it sends the state of the boards there, under {settings.Topic}.");
        if (!settings.HasHomeAssistant)
        {
            output.WriteLine($"Home Assistant will not find the boards, because the broker does not let this user write to {MqttSettings.HomeAssistant}/#. Other programs get all messages. To change that, allow it and run --mqtt again."
                + (before is { HasHomeAssistant: true } && before.Id == settings.Id ? " Boards that are there from earlier stay until you delete them in Home Assistant." : ""));
        }
    }

    /// <summary>
    /// Uses version 5 if the broker knows it, and then finds out whether this user may write. An old broker can refuse the
    /// version, hang up, or say nothing at all. So this comes after a connection that worked, and is no fault.
    /// </summary>
    private static async Task<MqttSettings> TryVersion5Async(MqttSettings settings)
    {
        var newer = settings with { IsVersion5 = true, ConnectLimit = TimeSpan.FromSeconds(5) };
        using var client = new MqttClientFactory().CreateMqttClient();
        try
        {
            await newer.ConnectAsync(client, isTry: true, default);
        }
        catch (Exception e) when (e is MonitorException or MqttProtocolViolationException)
        {
            return settings;
        }

        try
        {
            // Empty and not kept, so nobody takes them for news. They only show whether this user may write there.
            await newer.SendAsync(client, $"{settings.Topic}/setup", "", false, default);
            var hasHomeAssistant = await MqttSettings.TrySendAsync(client, settings.DiscoveryTopic(0), "", false, default);
            await client.DisconnectAsync();
            return settings with { IsVersion5 = true, HasHomeAssistant = hasHomeAssistant };
        }
        catch (Exception e) when (e is MqttCommunicationException or OperationCanceledException)
        {
            throw new MonitorException($"The connection to {settings.Host} broke at the first message. {e.Message}");
        }
    }
}
