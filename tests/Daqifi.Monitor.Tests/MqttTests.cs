using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace Daqifi.Monitor.Tests;

/// <summary>A monitor with a simulated board, and a broker with a password.</summary>
public sealed class MqttTests : IAsyncLifetime
{
    private const string Password = "right-password";

    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-mqtt-").FullName;
    private readonly SimulatedBoard _board = new();
    private readonly int _port = ValuesTests.FreePort();
    private readonly ConcurrentQueue<(string Topic, string Text, bool IsKept)> _messages = new();
    private readonly ConcurrentQueue<string> _subscriptions = new();
    private Func<string, Task> _whenItArrives = _ => Task.CompletedTask;
    private volatile Func<string, bool> _isRefused = _ => false;
    private volatile bool _isOld;
    private MqttServer _broker = null!;
    private WebApplication _app = null!;

    private Fleet Fleet => _app.Services.GetRequiredService<Fleet>();

    private MonitorEngine Engine => Fleet.Stations[0].Engine;

    private MqttView View => _app.Services.GetRequiredService<MqttSender>().View;

    private string SettingsPath => Path.Combine(_folder, "mqtt.json");

    private MqttSettings Settings => PrivateFile.Read<MqttSettings>(SettingsPath)!;

    public async Task InitializeAsync()
    {
        await StartBrokerAsync();
        await StartAsync();
        await Fleet.ConnectAsync(Fleet.Stations[0], "127.0.0.1", _board.Port, default);
    }

    public async Task DisposeAsync()
    {
        // First its writing to the folder has to end.
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _board.DisposeAsync();
        _broker.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory(DisplayName = "INV-138: A setup that does not work says why, and keeps the earlier one")]
    [InlineData("mqtt://localhost:1", Password, "can't be reached")]
    [InlineData(null, "wrong", "does not accept the name")]
    [InlineData("localhost:1883", Password, "has to look like")]
    [InlineData("mqtt://me:secret@localhost", Password, "without a user name")]
    public async Task A_setup_that_does_not_work_says_why(string? address, string password, string reason)
    {
        await SetUpAsync();
        var before = await File.ReadAllTextAsync(SettingsPath);

        var fault = await Assert.ThrowsAsync<MonitorException>(() => SetUpAsync(address, password));

        Assert.Contains(reason, fault.Message);
        Assert.Equal(before, await File.ReadAllTextAsync(SettingsPath));
    }

    [Fact(DisplayName = "INV-139, INV-140, INV-141: With the card, the state is there without voltages, and the monitor subscribes to nothing")]
    public async Task With_the_card_the_state_is_there_without_voltages()
    {
        await ConnectAsync();
        await Engine.StartAsync(TestSetup.Plan(), default);

        // For a moment, the board records already and the plan is not kept yet.
        await TestSetup.Eventually(() => State().GetProperty("recording").ValueKind == JsonValueKind.True && State().GetProperty("wanted").GetBoolean());

        var state = State();
        Assert.True(state.GetProperty("online").GetBoolean());
        Assert.False(state.GetProperty("live").GetBoolean());
        Assert.Equal(87, state.GetProperty("battery").GetInt32());
        Assert.Equal("online", Kept(Settings.StatusTopic));
        Assert.DoesNotContain(_messages, m => m.Topic.EndsWith("/values", StringComparison.Ordinal));
        Assert.DoesNotContain(_messages, m => m.Text.Contains(_board.SerialNumber.ToString("X16"), StringComparison.OrdinalIgnoreCase));
        Assert.Empty(_subscriptions);
    }

    [Fact(DisplayName = "INV-141, INV-142: Live samples bring the inputs to Home Assistant, and other inputs replace them")]
    public async Task Live_samples_bring_the_inputs_to_home_assistant()
    {
        await ConnectAsync();
        await Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true, Channels = [5, 0], Digital = true }, default);
        await TestSetup.Eventually(() => Values() is not null);

        var values = Values()!.Value;
        Assert.Equal(["AI0", "AI5", "DIO0"], values.EnumerateObject().Select(v => v.Name).Take(3));
        Assert.Equal(18, values.EnumerateObject().Count());
        Assert.InRange(values.GetProperty("AI5").GetDouble(), 0.1, 5);
        Assert.Null(Kept(Settings.BoardTopic(1) + "/values"));
        Assert.Equal(["AI0", "AI5"], Inputs("sensor", "ai"));
        Assert.Equal(16, Inputs("binary_sensor", "dio").Count);

        // Without a recording, the last inputs stay there, and are not available.
        await Engine.StopAsync(default);
        await TestSetup.Eventually(() => !State().GetProperty("live").GetBoolean());
        await RestartAsync();
        Assert.Equal(["AI0", "AI5"], Inputs("sensor", "ai"));

        await Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true, Channels = [3] }, default);
        await TestSetup.Eventually(() => Inputs("sensor", "ai") is ["AI3"]);
        Assert.Empty(Inputs("binary_sensor", "dio"));
    }

    [Fact(DisplayName = "INV-142, INV-160: Home Assistant has a sensor beside the volts of its input, and a removed one goes")]
    public async Task Home_assistant_has_a_sensor_beside_the_volts()
    {
        Engine.SetSensor(SensorTests.Oven());
        await ConnectAsync();
        await Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        await TestSetup.Eventually(() => Values() is not null);

        var values = Values()!.Value;
        // Both are sent with a limited number of decimals.
        Assert.Equal((values.GetProperty("AI5").GetDouble() - 1) * 50, values.GetProperty("sensors").GetProperty("AI5").GetDouble(), 0.001);
        var sensor = Component("ai5_sensor");
        Assert.Equal("Oven 2", sensor.GetProperty("name").GetString());
        Assert.Equal("°C", sensor.GetProperty("unit_of_measurement").GetString());
        Assert.Equal("temperature", sensor.GetProperty("device_class").GetString());
        Assert.Equal("V", Component("ai5").GetProperty("unit_of_measurement").GetString());

        // The file that runs keeps its sensor.
        Engine.RemoveSensor(5);
        Assert.True(Component("ai5_sensor").TryGetProperty("name", out _));
        await Engine.StopAsync(default);
        await TestSetup.Eventually(() => !Component("ai5_sensor").TryGetProperty("name", out _));
    }

    [Theory(DisplayName = "INV-198, INV-142: Home Assistant has all inputs of another board, and no more")]
    [InlineData(32)]
    [InlineData(20)]
    [InlineData(0)]
    public async Task Home_assistant_has_all_inputs_of_another_board(int digital)
    {
        await ConnectAsync();
        await using var large = new SimulatedBoard { SerialNumber = 99, Model = OtherBoardsTests.Many with { Digital = digital } };
        var station = await Fleet.AddAsync("127.0.0.1", large.Port, "Large", default);

        await station.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true, Channels = [0, 31], Digital = true }, default);

        await TestSetup.Eventually(() => Kept(Settings.DiscoveryTopic(station.Id)) is { } text && IsThere(text, "ai31") && (digital == 0 || IsThere(text, "dio0")));
        var description = Kept(Settings.DiscoveryTopic(station.Id))!;
        Assert.Equal(digital, Enumerable.Range(0, 32).Count(i => IsThere(description, $"dio{i}")));
        Assert.True(digital == 0 || IsThere(description, $"dio{digital - 1}"));
        bool IsThere(string text, string key) =>
            JsonDocument.Parse(text).RootElement.GetProperty("components").TryGetProperty(key, out var input) && input.TryGetProperty("name", out _);
    }

    private JsonElement Component(string key) =>
        JsonDocument.Parse(Kept(Settings.DiscoveryTopic(1))!).RootElement.GetProperty("components").GetProperty(key);

    [Fact(DisplayName = "INV-142: A new name does not make a second board, and a board that is removed goes")]
    public async Task A_board_that_is_removed_goes()
    {
        await ConnectAsync();
        await Fleet.RenameAsync(Fleet.Stations[0], "Wet \"lab\"", default);

        await TestSetup.Eventually(() => Device().GetProperty("device").GetProperty("name").GetString() == "Wet \"lab\"");
        Assert.Equal($"daqifi_{Settings.Id}_1", Device().GetProperty("device").GetProperty("identifiers")[0].GetString());
        Assert.Single(_messages.Select(m => m.Topic).Where(t => t.StartsWith("homeassistant/", StringComparison.Ordinal)).Distinct());

        await using var other = new SimulatedBoard { SerialNumber = 99 };
        var added = await Fleet.AddAsync("127.0.0.1", other.Port, "Other", default);
        await TestSetup.Eventually(() => Kept(Settings.DiscoveryTopic(added.Id)) is not null);
        await Fleet.RemoveAsync(added, default);
        await TestSetup.Eventually(() => Kept(Settings.DiscoveryTopic(added.Id)) is null && Kept(Settings.BoardTopic(added.Id)) is null);
        Assert.NotNull(Kept(Settings.DiscoveryTopic(1)));
    }

    [Fact(DisplayName = "INV-140: The broker says that the monitor is offline, after an end and after a broken connection")]
    public async Task The_broker_says_that_the_monitor_is_offline()
    {
        await ConnectAsync();
        var status = Settings.StatusTopic;

        // The connection breaks without a goodbye. The monitor connects again by itself.
        await _broker.DisconnectClientAsync($"daqifi-monitor-{Settings.Id}", new MqttServerClientDisconnectOptions { ReasonCode = MqttDisconnectReasonCode.UnspecifiedError });
        await TestSetup.Eventually(() => _messages.Any(m => m == (status, "offline", true)));
        await TestSetup.Eventually(() => Kept(status) == "online");

        await _app.StopAsync();
        Assert.Equal("offline", Kept(status));
    }

    [Fact(DisplayName = "INV-140: A state that does not get through is followed by offline, and online comes after the new states")]
    public async Task A_state_that_does_not_get_through_is_followed_by_offline()
    {
        await ConnectAsync();
        var (status, board) = (Settings.StatusTopic, Settings.BoardTopic(1));
        var goesOn = new TaskCompletionSource();
        _whenItArrives = topic => topic == board ? goesOn.Task : Task.CompletedTask;
        _messages.Clear();

        // The connection stays open, but the broker never confirms the new state.
        await Engine.StartAsync(TestSetup.Plan(), default);
        await TestSetup.Eventually(() => View is { IsConnected: false, Problem: not null });
        goesOn.SetResult();

        await TestSetup.Eventually(() => View.IsConnected && Kept(status) == "online");
        var order = _messages.Where(m => m.Topic == status || m.Topic == board).ToList();
        var offline = order.IndexOf((status, "offline", true));
        var online = order.IndexOf((status, "online", true));
        Assert.InRange(offline, 0, online - 1);
        Assert.Contains(order[offline..online], m => m.Topic == board);
        Assert.True(State().GetProperty("wanted").GetBoolean());
    }

    [Fact(DisplayName = "INV-140, INV-143: A file with the inputs that can't be written keeps no state back, of any board")]
    public async Task A_file_that_cant_be_written_keeps_no_state_back()
    {
        await ConnectAsync();
        await using var other = new SimulatedBoard { SerialNumber = 99 };
        var second = await Fleet.AddAsync("127.0.0.1", other.Port, "Other", default);
        Directory.CreateDirectory(Path.Combine(Fleet.Stations[0].Folder, "mqtt-inputs.json"));

        await Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true, Channels = [0] }, default);
        await TestSetup.Eventually(() => Values() is not null && State().GetProperty("live").GetBoolean());
        Assert.Equal(["AI0"], Inputs("sensor", "ai"));
        Assert.NotNull(Kept(Settings.BoardTopic(second.Id)));

        await Engine.StopAsync(default);
        await TestSetup.Eventually(() => !State().GetProperty("live").GetBoolean());
        Assert.Null(View.Problem);

        // It is kept as soon as it can be.
        Directory.Delete(Path.Combine(Fleet.Stations[0].Folder, "mqtt-inputs.json"));
        await TestSetup.Eventually(() => File.Exists(Path.Combine(Fleet.Stations[0].Folder, "mqtt-inputs.json")));
    }

    [Fact(DisplayName = "INV-143: A broker that is gone holds up nothing, and gets everything again")]
    public async Task A_broker_that_is_gone_holds_up_nothing()
    {
        await ConnectAsync();
        await _broker.StopAsync();
        _broker.Dispose();
        await TestSetup.Eventually(() => View is { IsConnected: false, Problem: not null });

        await Engine.StartAsync(TestSetup.Plan(), default);
        Assert.True(Engine.View().Online);

        await StartBrokerAsync();
        await TestSetup.Eventually(() => View.IsConnected);
        Assert.Equal("online", Kept(Settings.StatusTopic));
        Assert.True(State().GetProperty("recording").GetBoolean());
        Assert.NotNull(Kept(Settings.DiscoveryTopic(1)));
    }

    [Fact(DisplayName = "INV-138: An empty address takes the boards out of the broker, and then forgets it")]
    public async Task An_empty_address_takes_the_boards_out()
    {
        await ConnectAsync();
        await MqttSetup.RunAsync(new MonitorOptions { DataFolder = _folder }, new StringReader("\n"), new StringWriter());

        await _app.StopAsync();
        await _app.DisposeAsync();
        await StartAsync();

        await TestSetup.Eventually(() => !File.Exists(SettingsPath) && View.Host is null);
        Assert.Empty(await _broker.GetRetainedMessagesAsync());
    }

    [Fact(DisplayName = "INV-138: A broker that the owner sets up while the monitor still leaves the old one is kept")]
    public async Task A_broker_that_is_set_up_during_the_leaving_is_kept()
    {
        await ConnectAsync();
        var old = Settings;
        await MqttSetup.RunAsync(new MonitorOptions { DataFolder = _folder }, new StringReader("\n"), new StringWriter());
        var next = old with { Id = "next" };
        _whenItArrives = topic =>
        {
            if (topic == old.StatusTopic)
            {
                PrivateFile.Write(SettingsPath, next);
            }

            return Task.CompletedTask;
        };

        await _app.StopAsync();
        await _app.DisposeAsync();
        PrivateFile.Write(SettingsPath, old with { IsLeaving = true });
        await StartAsync();
        await TestSetup.Eventually(() => View is { Host: null, Problem: null } && Kept(old.BoardTopic(1)) is null && !File.Exists(SettingsPath + ".old"));
        await TestSetup.Eventually(() => File.Exists(SettingsPath));

        Assert.Equal(next, Settings);
        _whenItArrives = _ => Task.CompletedTask;
        await RestartAsync();
        Assert.Equal("online", Kept(next.StatusTopic));
    }

    [Fact(DisplayName = "INV-138: A broker that refuses the messages is no broker that works, and the setup says what to allow")]
    public async Task A_broker_that_refuses_the_messages_is_named_in_the_setup()
    {
        _isRefused = _ => true;

        var fault = await Assert.ThrowsAsync<MonitorException>(() => SetUpAsync());

        Assert.Contains("write to daqifi-monitor/#", fault.Message);
        Assert.False(File.Exists(SettingsPath));
    }

    [Fact(DisplayName = "INV-138, INV-143: A broker without a right for Home Assistant gets the state, and the setup says so")]
    public async Task A_broker_without_a_right_for_Home_Assistant_gets_the_state()
    {
        _isRefused = topic => topic.StartsWith(MqttSettings.HomeAssistant, StringComparison.Ordinal);

        Assert.Contains("will not find the boards", await SetUpAsync());
        await RestartAsync();

        await TestSetup.Eventually(() => View is { IsConnected: true, Problem: null } && Kept(Settings.BoardTopic(1)) is not null);
        Assert.Null(Kept(Settings.DiscoveryTopic(1)));
    }

    [Fact(DisplayName = "INV-143: The page says when the broker begins to refuse the messages, and the boards leave the broker when it allows them again")]
    public async Task The_page_says_when_the_broker_refuses_the_messages()
    {
        await ConnectAsync();
        _isRefused = _ => true;

        await TestSetup.Eventually(() => View is { IsConnected: false, Problem: { } problem } && problem.Contains("refuses the messages", StringComparison.Ordinal));

        await MqttSetup.RunAsync(new MonitorOptions { DataFolder = _folder }, new StringReader("\n"), new StringWriter());
        await _app.StopAsync();
        await _app.DisposeAsync();
        await StartAsync();
        await TestSetup.Eventually(() => View.Problem?.Contains("refuses the messages", StringComparison.Ordinal) == true);
        Assert.NotEmpty(await _broker.GetRetainedMessagesAsync());
        Assert.True(Settings.IsLeaving);

        _isRefused = _ => false;
        await TestSetup.Eventually(() => !File.Exists(SettingsPath) && View.Host is null);
        Assert.Empty(await _broker.GetRetainedMessagesAsync());
    }

    [Fact(DisplayName = "INV-142, INV-143: A removed board that the broker refuses to forget goes when it allows it again")]
    public async Task A_removed_board_goes_when_the_broker_allows_it_again()
    {
        await ConnectAsync();
        await using var other = new SimulatedBoard { SerialNumber = 99 };
        var added = await Fleet.AddAsync("127.0.0.1", other.Port, "Other", default);
        await TestSetup.Eventually(() => Kept(Settings.DiscoveryTopic(added.Id)) is not null && Kept(Settings.BoardTopic(added.Id)) is not null);

        _isRefused = topic => topic.StartsWith(MqttSettings.HomeAssistant, StringComparison.Ordinal);
        await Fleet.RemoveAsync(added, default);
        await TestSetup.Eventually(() => View.Problem?.Contains("homeassistant/#", StringComparison.Ordinal) == true);
        Assert.NotNull(Kept(Settings.DiscoveryTopic(added.Id)));

        _isRefused = _ => false;
        await TestSetup.Eventually(() => Kept(Settings.DiscoveryTopic(added.Id)) is null && Kept(Settings.BoardTopic(added.Id)) is null);
        await TestSetup.Eventually(() => View is { IsConnected: true, Problem: null });
    }

    [Fact(DisplayName = "INV-138: A broker that knows only version 3.1.1 works too")]
    public async Task A_broker_that_knows_only_the_older_version_works()
    {
        _isOld = true;

        await ConnectAsync();

        Assert.False(Settings.IsVersion5);
        Assert.Equal("online", Kept(Settings.StatusTopic));
    }

    [Theory(DisplayName = "INV-143: Broken settings do not end the monitor")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"address":"mqtt://localhost:99999","id":"a"}""")]
    [InlineData("""{"address":"mqtt://localhost","id":"a/#"}""")]
    public async Task Broken_settings_do_not_end_the_monitor(string content)
    {
        await File.WriteAllTextAsync(SettingsPath, content);
        await _app.StopAsync();
        await _app.DisposeAsync();
        await StartAsync();

        await TestSetup.Eventually(() => View.Problem is not null);

        Assert.Contains("--mqtt", View.Problem);
        await Task.Delay(200);
        Assert.False(_app.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    private string? Kept(string topic) =>
        _broker.GetRetainedMessagesAsync().GetAwaiter().GetResult().FirstOrDefault(m => m.Topic == topic)?.ConvertPayloadToString();

    private JsonElement State() => JsonDocument.Parse(Kept(Settings.BoardTopic(1)) ?? "{}").RootElement;

    private JsonElement Device() => JsonDocument.Parse(Kept(Settings.DiscoveryTopic(1))!).RootElement;

    private JsonElement? Values() => _messages.LastOrDefault(m => m.Topic == Settings.BoardTopic(1) + "/values") is { Text: { } text } ? JsonDocument.Parse(text).RootElement : null;

    /// <summary>The inputs that Home Assistant shows. One with nothing but a platform is taken out.</summary>
    private List<string> Inputs(string platform, string start) => Device().GetProperty("components").EnumerateObject()
        .Where(c => c.Name.StartsWith(start, StringComparison.Ordinal) && c.Value.GetProperty("platform").GetString() == platform && c.Value.TryGetProperty("name", out _))
        .Select(c => c.Value.GetProperty("name").GetString()!)
        .ToList();

    private async Task ConnectAsync()
    {
        Assert.Contains("accepts the monitor", await SetUpAsync());
        await RestartAsync();
    }

    private async Task RestartAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _messages.Clear();
        await StartAsync();
        await TestSetup.Eventually(() => View.IsConnected && Engine.View().Online && State().GetProperty("online").GetBoolean());
    }

    private async Task<string> SetUpAsync(string? address = null, string password = Password)
    {
        var output = new StringWriter();
        await MqttSetup.RunAsync(
            new MonitorOptions { DataFolder = _folder }, new StringReader($"{address ?? $"mqtt://127.0.0.1:{_port}"}\nmonitor\n{password}\n"), output);
        return output.ToString();
    }

    private async Task StartBrokerAsync()
    {
        var factory = new MqttServerFactory();
        _broker = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None).WithDefaultEndpointPort(_port).Build());
        _broker.ValidatingConnectionAsync += c =>
        {
            c.ReasonCode = _isOld && c.ProtocolVersion == MqttProtocolVersion.V500 ? MqttConnectReasonCode.UnsupportedProtocolVersion : c is { UserName: "monitor", Password: Password } ? MqttConnectReasonCode.Success : MqttConnectReasonCode.BadUserNameOrPassword;
            return Task.CompletedTask;
        };
        _broker.InterceptingPublishAsync += p =>
        {
            if (_isRefused(p.ApplicationMessage.Topic))
            {
                p.ProcessPublish = false;
                p.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized;
                return Task.CompletedTask;
            }

            _messages.Enqueue((p.ApplicationMessage.Topic, p.ApplicationMessage.ConvertPayloadToString() ?? "", p.ApplicationMessage.Retain));
            return _whenItArrives(p.ApplicationMessage.Topic);
        };
        _broker.ClientSubscribedTopicAsync += s =>
        {
            _subscriptions.Enqueue(s.TopicFilter.Topic);
            return Task.CompletedTask;
        };
        await _broker.StartAsync();
    }

    private async Task StartAsync()
    {
        _app = await MonitorApp.CreateAsync(
            new MonitorOptions { Port = 0, DataFolder = _folder }, new ListFinder(), lookEvery: TimeSpan.FromMilliseconds(100), valuesEvery: TimeSpan.FromMilliseconds(50));
        await _app.StartAsync();
    }
}
