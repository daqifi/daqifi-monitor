using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using StatusCodes = Opc.Ua.StatusCodes;

namespace Daqifi.Monitor.Tests;

/// <summary>A monitor with a simulated board, and a program that reads it with OPC UA.</summary>
public sealed class OpcTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-opcua-").FullName;
    private readonly string _clientFolder = Directory.CreateTempSubdirectory("monitor-opcua-client-").FullName;
    private readonly HttpClient _page = new();
    private readonly SimulatedBoard _board = new();
    private readonly int _port = ValuesTests.FreePort();
    private readonly ITelemetryContext _telemetry = DefaultTelemetry.Create(_ => { });
    private ApplicationInstance _client = null!;
    private WebApplication _app = null!;
    private bool _isBoardGone;

    private Fleet Fleet => _app.Services.GetRequiredService<Fleet>();

    private MonitorEngine Engine => Fleet.Stations[0].Engine;

    public async Task InitializeAsync()
    {
        _page.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        _client = new ApplicationInstance(_telemetry) { ApplicationName = "Test", ApplicationType = ApplicationType.Client };
        await _client.Build("urn:test", "urn:test").AsClient()
            .AddSecurityConfiguration(
                [
                    new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = Path.Combine(_clientFolder, "own"),
                        SubjectName = "CN=Test",
                        CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType,
                    },
                ],
                _clientFolder)
            .SetAutoAcceptUntrustedCertificates(true)
            .CreateAsync();
        await _client.CheckApplicationInstanceCertificatesAsync(true);
        await StartAsync();
        await Fleet.ConnectAsync(Fleet.Stations[0], "127.0.0.1", _board.Port, default);
    }

    public async Task DisposeAsync()
    {
        _page.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _client.DisposeAsync();
        if (!_isBoardGone)
        {
            await _board.DisposeAsync();
        }

        Directory.Delete(_folder, recursive: true);
        Directory.Delete(_clientFolder, recursive: true);
    }

    [Fact(DisplayName = "INV-144, INV-146: No port is open until the owner turns it on, and a program keeps its trust over a restart")]
    public async Task No_port_is_open_until_the_owner_turns_it_on()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync("any"));

        var password = await TurnOnAsync();
        string certificate;
        await using (var session = await ConnectAsync(password))
        {
            certificate = Convert.ToHexString(session.ConfiguredEndpoint.Description.ServerCertificate.ToArray());
        }

        Assert.DoesNotContain(password, File.ReadAllText(Path.Combine(_folder, "opcua.json")));
        Assert.DoesNotContain(password, await _page.GetStringAsync(Url("api/opcua")));

        await RestartAsync();
        await EventuallyAsync(async () =>
        {
            await using var session = await ConnectAsync(password);
            return Convert.ToHexString(session.ConfiguredEndpoint.Description.ServerCertificate.ToArray()) == certificate;
        });

        var next = await TurnOnAsync();
        await AssertRefusedAsync(StatusCodes.BadUserAccessDenied, () => ConnectAsync(password));
        await (await ConnectAsync(next)).DisposeAsync();

        (await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = false })).EnsureSuccessStatusCode();
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(next));
        Assert.False(File.Exists(Path.Combine(_folder, "opcua.json")));
    }

    [Fact(DisplayName = "INV-144: Nobody comes in without the password, or without encryption")]
    public async Task Nobody_comes_in_without_the_password()
    {
        var password = await TurnOnAsync();

        await AssertRefusedAsync(StatusCodes.BadUserAccessDenied, () => ConnectAsync("wrong"));
        await AssertRefusedAsync(StatusCodes.BadUserAccessDenied, () => ConnectAsync(password, "admin"));
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(password, security: MessageSecurityMode.None));
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(null));
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(password, security: MessageSecurityMode.Sign));
        await (await ConnectAsync(password)).DisposeAsync();
    }

    [Theory(DisplayName = "INV-145: Other computers reach the port only if the owner allows it, and the answer has the address that they used")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Other_computers_reach_the_port_only_if_the_owner_allows_it(bool forOthers)
    {
        if (ValuesTests.AddressHere() is not { } here)
        {
            return;
        }

        var password = await TurnOnAsync(forOthers);
        if (!forOthers)
        {
            using var tcp = new TcpClient();
            var refusal = await Assert.ThrowsAsync<SocketException>(() => tcp.ConnectAsync(here, _port).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(SocketError.ConnectionRefused, refusal.SocketErrorCode);
            return;
        }

        await using var session = await ConnectAsync(password, host: here.ToString());
        Assert.Equal(here.ToString(), new Uri(session.ConfiguredEndpoint.Description.EndpointUrl!).Host);
    }

    [Fact(DisplayName = "INV-145: Another device sees that it is on, and can't change it")]
    public async Task Another_device_cannot_change_it()
    {
        var password = await TurnOnAsync();
        _page.DefaultRequestHeaders.Add("X-Forwarded-For", "100.64.0.2");

        Assert.Equal(HttpStatusCode.Forbidden, (await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = true, Port = _port })).StatusCode);

        var settings = await _page.GetFromJsonAsync<JsonElement>(Url("api/opcua"));
        Assert.True(settings.GetProperty("isOn").GetBoolean());
        Assert.False(settings.GetProperty("canChange").GetBoolean());
        await (await ConnectAsync(password)).DisposeAsync();
    }

    [Fact(DisplayName = "INV-146: A port in use changes nothing, also at the start of the monitor")]
    public async Task A_port_in_use_changes_nothing()
    {
        var password = await TurnOnAsync();
        var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var taken = ((IPEndPoint)other.LocalEndpoint).Port;

        Assert.Equal(HttpStatusCode.Conflict, (await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = true, Port = taken })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = true, Port = 80 })).StatusCode);
        await (await ConnectAsync(password)).DisposeAsync();
        other.Stop();

        await _app.StopAsync();
        await _app.DisposeAsync();
        other = new TcpListener(IPAddress.Loopback, _port);
        other.Start();
        await StartAsync();
        await EventuallyAsync(async () => (await _page.GetStringAsync(Url("api/opcua"))).Contains("can't start on port", StringComparison.Ordinal));
        await EventuallyAsync(() => Task.FromResult(Engine.View().Online));
        other.Stop();
        await (await ConnectAsync(await TurnOnAsync())).DisposeAsync();
    }

    [Theory(DisplayName = "INV-146: Broken settings keep the port closed and the monitor running, and a new choice works")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"port":70000,"forOthers":false,"passwordHash":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="}""")]
    public async Task Broken_settings_keep_the_monitor_running(string content)
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, "opcua.json"), content);
        await RestartAsync();

        await EventuallyAsync(async () => (await _page.GetStringAsync(Url("api/opcua"))).Contains("can't be read", StringComparison.Ordinal));
        await EventuallyAsync(() => Task.FromResult(Engine.View().Online));
        Assert.False(_app.Lifetime.ApplicationStopping.IsCancellationRequested);
        await (await ConnectAsync(await TurnOnAsync())).DisposeAsync();
        Assert.Contains("\"problem\":null", await _page.GetStringAsync(Url("api/opcua")));
    }

    [Fact(DisplayName = "INV-145, INV-146: A failed look for new addresses leaves the recording and the server alone, and a new address keeps the certificate")]
    public async Task A_failed_look_for_new_addresses_leaves_the_recording_alone()
    {
        var password = await TurnOnAsync(forOthers: true);
        await Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        var desk = _app.Services.GetRequiredService<OpcDesk>();
        var fingerprint = desk.Fingerprint;

        desk.FindAddresses = () => throw new System.Net.NetworkInformation.NetworkInformationException();
        desk.LookEvery = TimeSpan.Zero;
        await TestSetup.Eventually(() => desk.Problem?.Contains("look for new addresses", StringComparison.Ordinal) == true);

        var samples = Engine.View().LiveRows;
        await TestSetup.Eventually(() => Engine.View().LiveRows > samples);
        Assert.False(_app.Lifetime.ApplicationStopping.IsCancellationRequested);
        await (await ConnectAsync(password)).DisposeAsync();

        // Now it finds one that it did not know, and starts again with the same certificate.
        desk.FindAddresses = () => ["192.0.2.77"];
        await TestSetup.Eventually(() => desk.Problem is null);
        await EventuallyAsync(async () =>
        {
            await (await ConnectAsync(password)).DisposeAsync();
            return true;
        });
        Assert.Equal(fingerprint, desk.Fingerprint);
    }

    [Fact(DisplayName = "INV-144, INV-146: A server that does not stop is no success for the owner, takes no password, and a second try stops it")]
    public async Task A_server_that_does_not_stop_is_no_success()
    {
        var password = await TurnOnAsync(forOthers: true);
        var desk = _app.Services.GetRequiredService<OpcDesk>();
        desk.BeforeStop = () => throw new IOException("as the test wants it");

        var answer = await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = false });
        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        Assert.Contains("did not stop", await answer.Content.ReadAsStringAsync());
        var state = await _page.GetStringAsync(Url("api/opcua"));
        Assert.Contains("\"isOn\":true", state);
        Assert.Contains($"\"port\":{_port},\"forOthers\":true", state);
        Assert.Contains("did not stop", state);
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(password));
        Assert.True(Engine.View().Online);

        desk.BeforeStop = () => Task.CompletedTask;
        Assert.Equal(HttpStatusCode.OK, (await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = false })).StatusCode);
        Assert.Contains("\"isOn\":false", await _page.GetStringAsync(Url("api/opcua")));
        Assert.DoesNotContain("did not stop", await _page.GetStringAsync(Url("api/opcua")));
        using (var tcp = new TcpClient())
        {
            await Assert.ThrowsAsync<SocketException>(() => tcp.ConnectAsync(IPAddress.Loopback, _port));
        }

        // The monitor tries again by itself too.
        await TurnOnAsync();
        desk.BeforeStop = () => throw new IOException("as the test wants it");
        await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = false });
        desk.BeforeStop = () => Task.CompletedTask;
        desk.LookEvery = TimeSpan.Zero;
        await EventuallyAsync(async () => (await _page.GetStringAsync(Url("api/opcua"))).Contains("\"isOn\":false", StringComparison.Ordinal));
        await (await ConnectAsync(await TurnOnAsync())).DisposeAsync();
    }

    [Fact(DisplayName = "INV-146: A broken certificate does not stop the server for good")]
    public async Task A_broken_certificate_is_replaced()
    {
        await (await ConnectAsync(await TurnOnAsync())).DisposeAsync();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_folder, "opcua", "own"), "*", SearchOption.AllDirectories))
        {
            await File.WriteAllTextAsync(file, "broken");
        }

        await (await ConnectAsync(await TurnOnAsync())).DisposeAsync();
    }

    [Fact(DisplayName = "INV-147, INV-148: With the card, the state is there and no input has a value, and a question asks the board nothing")]
    public async Task With_the_card_no_input_has_a_value()
    {
        await Engine.StartAsync(Plan(), default);
        await Engine.TickAsync(default);
        await using var session = await ConnectAsync(await TurnOnAsync());
        var asked = _board.Commands.Count;

        await EventuallyAsync(async () => (await ReadAsync(session, "1.Recording")).WrappedValue == true);
        Assert.Equal(true, (await ReadAsync(session, "1.Online")).WrappedValue);
        Assert.Equal((double)_board.BatteryPercent, (await ReadAsync(session, "1.Battery")).WrappedValue);
        Assert.Equal(0L, (await ReadAsync(session, "1.LostSamples")).WrappedValue);
        foreach (var input in new[] { "1.AI0", "1.AI15", "1.DIO0" })
        {
            var value = await ReadAsync(session, input);
            Assert.Equal(StatusCodes.BadOutOfService, value.StatusCode);
            Assert.True(value.WrappedValue.IsNull);
        }

        Assert.Equal(asked, _board.Commands.Count);
    }

    [Fact(DisplayName = "INV-147: The values are those of the recording, and a board out of reach has no old ones")]
    public async Task The_values_are_those_of_the_recording()
    {
        await Engine.StartAsync(Plan() with { WithoutCard = true, Channels = [5, 0], Digital = true }, default);
        await using var session = await ConnectAsync(await TurnOnAsync());
        await EventuallyAsync(async () => StatusCode.IsGood((await ReadAsync(session, "1.AI0")).StatusCode));
        var (first, second) = ((await ReadAsync(session, "1.AI0")).WrappedValue, (await ReadAsync(session, "1.AI5")).WrappedValue);
        Assert.True(StatusCode.IsGood((await ReadAsync(session, "1.DIO15")).StatusCode));
        Assert.Equal(StatusCodes.BadOutOfService, (await ReadAsync(session, "1.AI1")).StatusCode);

        _isBoardGone = true;
        await _board.DisposeAsync();
        await EventuallyAsync(() => Task.FromResult(Engine.View().Values is null));
        await Engine.TickAsync(default);
        await EventuallyAsync(async () => (await ReadAsync(session, "1.Online")).WrappedValue == false);
        foreach (var unknown in new[] { "1.AI0", "1.DIO0", "1.Battery", "1.Recording", "1.Samples" })
        {
            Assert.Equal(StatusCodes.BadNoCommunication, (await ReadAsync(session, unknown)).StatusCode);
        }

        Assert.Equal(true, (await ReadAsync(session, "1.RecordingWanted")).WrappedValue);
        Assert.True(StatusCode.IsGood((await ReadAsync(session, "1.LastContact")).StatusCode));

        var library = Fleet.Stations[0].Library;
        using var csv = new StringWriter();
        await library.WriteCsvAsync(Assert.Single(library.List()), csv, default);
        var rows = csv.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(r => r.Split(',')).ToList();
        Assert.Contains(rows, r => IsNear(r[1], first));
        Assert.Contains(rows, r => IsNear(r[2], second));
    }

    [Fact(DisplayName = "INV-198, INV-147: A board has a node for each of its inputs, and for no more")]
    public async Task A_board_has_a_node_for_each_of_its_inputs()
    {
        await using var large = new SimulatedBoard { SerialNumber = 99, Model = OtherBoardsTests.Many };
        var station = await Fleet.AddAsync("127.0.0.1", large.Port, "Large", default);
        await station.Engine.StartAsync(Plan() with { WithoutCard = true, Channels = [31], Digital = true }, default);
        await using var session = await ConnectAsync(await TurnOnAsync());

        await EventuallyAsync(async () => StatusCode.IsGood((await ReadAsync(session, station.Id + ".AI31")).StatusCode));
        Assert.True(StatusCode.IsGood((await ReadAsync(session, station.Id + ".DIO31")).StatusCode));
        Assert.Equal(StatusCodes.BadNodeIdUnknown, (await ReadAsync(session, station.Id + ".AI32")).StatusCode);
        Assert.Equal(StatusCodes.BadNodeIdUnknown, (await ReadAsync(session, "1.AI16")).StatusCode);
    }

    [Fact(DisplayName = "INV-149, INV-160: A sensor has a node with its name and unit, which keeps its address after a change")]
    public async Task A_sensor_has_a_node_with_its_name_and_unit()
    {
        Engine.SetSensor(SensorTests.Oven());
        await Engine.StartAsync(Plan() with { WithoutCard = true }, default);
        await using var session = await ConnectAsync(await TurnOnAsync());
        await EventuallyAsync(async () => StatusCode.IsGood((await ReadAsync(session, "1.AI5Sensor")).StatusCode));

        async Task<string> NameAsync() => (await session.ReadNodeAsync(Node(session, "1.AI5Sensor"), default)).DisplayName.Text!;
        async Task<EUInformation> UnitAsync()
        {
            var value = (await ReadAsync(session, "1.AI5Sensor.EngineeringUnits")).WrappedValue;
#pragma warning disable CS8600
            return value.TryGetStructure(out EUInformation unit) ? unit : throw new InvalidOperationException("No unit.");
#pragma warning restore CS8600
        }

        Assert.Equal("Oven 2", await NameAsync());
        Assert.Equal(4408652, (await UnitAsync()).UnitId);

        await Engine.StopAsync(default);
        Engine.SetSensor(SensorTests.Oven() with { Name = "Kiln", Unit = "bar/s" });
        await EventuallyAsync(async () => await NameAsync() == "Kiln");
        Assert.Equal((-1, "bar/s"), ((await UnitAsync()).UnitId, (await UnitAsync()).DisplayName.Text));

        Engine.RemoveSensor(5);
        await EventuallyAsync(async () => (await ReadAsync(session, "1.AI5Sensor")).StatusCode == StatusCodes.BadNodeIdUnknown);
        Assert.Equal(StatusCodes.BadOutOfService, (await ReadAsync(session, "1.AI5")).StatusCode);
    }

    [Fact(DisplayName = "INV-148: A program can write nothing, call nothing of the monitor and take no board away")]
    public async Task A_program_can_only_read()
    {
        await using var session = await ConnectAsync(await TurnOnAsync());
        var before = _board.Commands.Count;

        var written = await session.WriteAsync(
            null, new[] { "1.RecordingWanted", "1.AI0" }.Select(n => new WriteValue { NodeId = Node(session, n), AttributeId = Attributes.Value, Value = new DataValue(new Variant(true)) }).ToArray(), default);
        var deleted = await session.DeleteNodesAsync(null, new[] { new DeleteNodesItem { NodeId = Node(session, "1") } }, default);

        Assert.All(written.Results.ToArray()!, r => Assert.Equal(StatusCodes.BadNotWritable, r));
        Assert.All(deleted.Results.ToArray()!, r => Assert.True(StatusCode.IsBad(r)));
        Assert.True(StatusCode.IsGood((await ReadAsync(session, "1.Online")).StatusCode));
        Assert.Empty(await NamesUnderAsync(session, "1", NodeClass.Method));
        Assert.Equal(before, _board.Commands.Count);
    }

    [Fact(DisplayName = "INV-149: A new name keeps the addresses, and a board that comes or goes is there or gone without a new connection")]
    public async Task Boards_come_and_go()
    {
        await using var session = await ConnectAsync(await TurnOnAsync());
        Assert.Equal(["Board 1"], await NamesUnderAsync(session, "boards", NodeClass.Object));

        await Fleet.RenameAsync(Fleet.Stations[0], "Wet lab", default);
        await EventuallyAsync(async () => (await NamesUnderAsync(session, "boards", NodeClass.Object)) is ["Wet lab"]);
        Assert.Equal(true, (await ReadAsync(session, "1.Online")).WrappedValue);

        await using var second = new SimulatedBoard { SerialNumber = 1002 };
        var station = await Fleet.AddAsync("127.0.0.1", second.Port, "Dry lab", default);
        await EventuallyAsync(async () => (await NamesUnderAsync(session, "boards", NodeClass.Object)).Order().ToList() is ["Dry lab", "Wet lab"]);
        var id = station.Id.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(44, (await NamesUnderAsync(session, id, NodeClass.Variable)).Count);

        await Fleet.RemoveAsync(station, default);
        await EventuallyAsync(async () => (await NamesUnderAsync(session, "boards", NodeClass.Object)) is ["Wet lab"]);
        Assert.Equal(StatusCodes.BadNodeIdUnknown, (await ReadAsync(session, id + ".Online")).StatusCode);
    }

    private static RecordingPlan Plan() => TestSetup.Plan() with { RateHz = 100 };

    private static bool IsNear(string text, Variant value) => Math.Abs(double.Parse(text, CultureInfo.InvariantCulture) - (double)value) < 1e-5;

    private static NodeId Node(ISession session, string name) => new(name, (ushort)session.NamespaceUris.GetIndex(OpcNodes.Namespace));

    private static async Task<DataValue> ReadAsync(ISession session, string name) =>
        (await session.ReadAsync(null, 0, TimestampsToReturn.Both, new[] { new ReadValueId { NodeId = Node(session, name), AttributeId = Attributes.Value } }, default)).Results[0];

    private static async Task<List<string>> NamesUnderAsync(ISession session, string name, NodeClass kind)
    {
        var answer = await session.BrowseAsync(
            null,
            null,
            0,
            new[]
            {
                new BrowseDescription
                {
                    NodeId = Node(session, name),
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                    IncludeSubtypes = true,
                    NodeClassMask = (uint)kind,
                    ResultMask = (uint)BrowseResultMask.All,
                },
            },
            default);
        return answer.Results[0].References.ToArray()!.Select(r => r.DisplayName.Text!).ToList();
    }

    private static async Task AssertRefusedAsync(StatusCode why, Func<Task> attempt) =>
        Assert.Equal(why, (await Assert.ThrowsAsync<ServiceResultException>(attempt)).StatusCode);

    private Task<ISession> ConnectAsync(string? password, string user = OpcDesk.User, MessageSecurityMode security = MessageSecurityMode.SignAndEncrypt, string host = "127.0.0.1")
    {
        var configuration = _client.ApplicationConfiguration!;
        var endpoint = new EndpointDescription($"opc.tcp://{host}:{_port}")
        {
            SecurityMode = security,
            SecurityPolicyUri = security == MessageSecurityMode.None ? SecurityPolicies.None : SecurityPolicies.Basic256Sha256,
        };
        return new DefaultSessionFactory(_telemetry).CreateAsync(
            configuration,
            new ConfiguredEndpoint(null, endpoint, EndpointConfiguration.Create(configuration)),
            updateBeforeConnect: true,
            checkDomain: false,
            "Test",
            60_000,
            password is null ? new UserIdentity() : new UserIdentity(user, Encoding.UTF8.GetBytes(password)),
            default,
            default);
    }

    private string Url(string path) => $"{_app.Urls.First()}/{path}";

    private async Task StartAsync()
    {
        _app = await MonitorApp.CreateAsync(new MonitorOptions { Port = 0, DataFolder = _folder }, new ListFinder());
        await _app.StartAsync();
    }

    private async Task RestartAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await StartAsync();
    }

    private async Task<string> TurnOnAsync(bool forOthers = false)
    {
        var answer = await _page.PostAsJsonAsync(Url("api/opcua"), new { IsOn = true, Port = _port, ForOthers = forOthers });
        answer.EnsureSuccessStatusCode();
        return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("password").GetString()!;
    }

    private static async Task EventuallyAsync(Func<Task<bool>> isTrue)
    {
        for (var i = 0; i < 300; i++)
        {
            try
            {
                if (await isTrue())
                {
                    return;
                }
            }
            catch (ServiceResultException)
            {
                // Not open yet.
            }

            await Task.Delay(50);
        }

        Assert.Fail("It did not happen.");
    }
}
