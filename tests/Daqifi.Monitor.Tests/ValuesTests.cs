using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Monitor.Tests;

/// <summary>A monitor with a simulated board, and a program that reads its values like Prometheus.</summary>
public sealed class ValuesTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-values-").FullName;
    private readonly HttpClient _page = new();
    private readonly HttpClient _prometheus = new();
    private readonly SimulatedBoard _board = new();
    private readonly int _port = FreePort();
    private WebApplication _app = null!;
    private bool _isBoardGone;

    private Fleet Fleet => _app.Services.GetRequiredService<Fleet>();

    public async Task InitializeAsync()
    {
        _page.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        await StartAsync();
        await Fleet.ConnectAsync(Fleet.Stations[0], "127.0.0.1", _board.Port, default);
    }

    public async Task DisposeAsync()
    {
        _page.Dispose();
        _prometheus.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        if (!_isBoardGone)
        {
            await _board.DisposeAsync();
        }

        Directory.Delete(_folder, recursive: true);
    }

    [Fact(DisplayName = "INV-125, INV-128: No port is open until the owner turns it on, and it stays on over a restart")]
    public async Task No_port_is_open_until_the_owner_turns_it_on()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => AskAsync("any"));

        var token = await TurnOnAsync();
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync("any")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync(null)).StatusCode);
        Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(_folder, "values.json")));
        Assert.DoesNotContain(token, await _page.GetStringAsync(Url("api/values")));

        await _app.StopAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => AskAsync(token));
        await _app.DisposeAsync();
        await StartAsync();
        await EventuallyAsync(async () => (await AskAsync(token)).StatusCode == HttpStatusCode.OK);

        var next = await TurnOnAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync(token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(next)).StatusCode);

        (await _page.PostAsJsonAsync(Url("api/values"), new { IsOn = false })).EnsureSuccessStatusCode();
        await Assert.ThrowsAsync<HttpRequestException>(() => AskAsync(next));
        Assert.False(File.Exists(Path.Combine(_folder, "values.json")));
    }

    [Theory(DisplayName = "INV-127: The port has the values and nothing else")]
    [InlineData("GET", "/")]
    [InlineData("GET", "/api/state")]
    [InlineData("GET", "/api/fleet")]
    [InlineData("POST", "/api/stop")]
    [InlineData("POST", "/metrics")]
    public async Task The_port_has_the_values_and_nothing_else(string method, string path)
    {
        var token = await TurnOnAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(token, path, method)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _page.GetAsync(Url("metrics"))).StatusCode);
    }

    [Theory(DisplayName = "INV-127: Other computers reach the port only if the owner allows it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Other_computers_reach_the_port_only_if_the_owner_allows_it(bool forOthers)
    {
        if (AddressHere() is not { } here)
        {
            return;
        }

        await TurnOnAsync(forOthers);

        using var client = new TcpClient();
        var connecting = client.ConnectAsync(here, _port).WaitAsync(TimeSpan.FromSeconds(10));
        if (forOthers)
        {
            await connecting;
        }
        else
        {
            var refusal = await Assert.ThrowsAsync<SocketException>(() => connecting);
            Assert.Equal(SocketError.ConnectionRefused, refusal.SocketErrorCode);
        }
    }

    [Fact(DisplayName = "INV-126: Another device sees that it is on, and can't change it")]
    public async Task Another_device_cannot_change_it()
    {
        var token = await TurnOnAsync();
        _page.DefaultRequestHeaders.Add("X-Forwarded-For", "100.64.0.2");

        Assert.Equal(HttpStatusCode.Forbidden, (await _page.PostAsJsonAsync(Url("api/values"), new { IsOn = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _page.PostAsJsonAsync(Url("api/values"), new { IsOn = true, Port = _port, ForOthers = true })).StatusCode);

        var settings = await _page.GetFromJsonAsync<JsonElement>(Url("api/values"));
        Assert.True(settings.GetProperty("isOn").GetBoolean());
        Assert.False(settings.GetProperty("canChange").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(token)).StatusCode);
    }

    [Fact(DisplayName = "INV-128: A port in use changes nothing, also at the start of the monitor")]
    public async Task A_port_in_use_changes_nothing()
    {
        var token = await TurnOnAsync();
        var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var taken = ((IPEndPoint)other.LocalEndpoint).Port;

        Assert.Equal(HttpStatusCode.Conflict, (await _page.PostAsJsonAsync(Url("api/values"), new { IsOn = true, Port = taken })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _page.PostAsJsonAsync(Url("api/values"), new { IsOn = true, Port = 80 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(token)).StatusCode);
        other.Stop();

        await _app.StopAsync();
        await _app.DisposeAsync();
        other = new TcpListener(IPAddress.Loopback, _port);
        other.Start();
        await StartAsync();
        await EventuallyAsync(async () => (await _page.GetStringAsync(Url("api/values"))).Contains("can't be offered", StringComparison.Ordinal));
        await EventuallyAsync(() => Task.FromResult(Fleet.Stations[0].Engine.View().Online));
        other.Stop();
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(await TurnOnAsync())).StatusCode);
    }

    [Theory(DisplayName = "INV-128: Broken settings keep the port closed and the monitor running, and a new choice works")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"port":70000,"forOthers":false}""")]
    [InlineData("""{"port":70000,"forOthers":false,"tokenHash":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="}""")]
    [InlineData("""{"port":8789,"forOthers":false,"tokenHash":"short"}""")]
    public async Task Broken_settings_keep_the_monitor_running(string content)
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await File.WriteAllTextAsync(Path.Combine(_folder, "values.json"), content);

        await StartAsync();

        await EventuallyAsync(async () => (await _page.GetStringAsync(Url("api/values"))).Contains("can't be read", StringComparison.Ordinal));
        await EventuallyAsync(() => Task.FromResult(Fleet.Stations[0].Engine.View().Online));
        Assert.False(_app.Lifetime.ApplicationStopping.IsCancellationRequested);
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(await TurnOnAsync())).StatusCode);
        Assert.Contains("\"problem\":null", await _page.GetStringAsync(Url("api/values")));
    }

    [Fact(DisplayName = "INV-129, INV-130: With the card, the state is there and no voltage, and a request asks the board nothing")]
    public async Task With_the_card_the_state_is_there_and_no_voltage()
    {
        await Fleet.RenameAsync(Fleet.Stations[0], "The \"wet\" lab \\ 2", default);
        await Engine.StartAsync(Plan(), default);
        await Engine.TickAsync(default);
        var asked = _board.Commands.Count;

        var values = Read();

        Assert.Equal(asked, _board.Commands.Count);
        const string Board = "id=\"1\",board=\"The \\\"wet\\\" lab \\\\ 2\"";
        Assert.Equal(1, values[$"daqifi_board_online{{{Board}}}"]);
        Assert.Equal(1, values[$"daqifi_recording_running{{{Board}}}"]);
        Assert.Equal(1, values[$"daqifi_recording_wanted{{{Board}}}"]);
        Assert.Equal(_board.BatteryPercent / 100.0, values[$"daqifi_board_battery_ratio{{{Board}}}"]);
        Assert.Equal(0, values[$"daqifi_recording_lost_samples_total{{{Board}}}"]);
        Assert.InRange(values[$"daqifi_recording_samples_total{{{Board}}}"], 1, 10_000);
        Assert.Contains(values, v => v.Key.StartsWith("daqifi_next_collection", StringComparison.Ordinal));
        Assert.DoesNotContain(values, v => v.Key.StartsWith("daqifi_input_volts", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-131: Without the card, the voltages are those of the recording")]
    public async Task Without_the_card_the_voltages_are_those_of_the_recording()
    {
        // Not in the order of their numbers: the board sends them in that order all the same.
        await Engine.StartAsync(Plan() with { WithoutCard = true, Channels = [5, 0], Digital = true }, default);
        var values = Read();
        await Engine.StopAsync(default);

        var library = Fleet.Stations[0].Library;
        using var csv = new StringWriter();
        await library.WriteCsvAsync(Assert.Single(library.List()), csv, default);
        var rows = csv.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(r => r.Split(',')).ToList();
        var (first, second) = (values[Input("volts", "AI0")], values[Input("volts", "AI5")]);

        Assert.Contains(rows, r => Math.Abs(Number(r[1]) - first) < 1e-5 && Math.Abs(Number(r[2]) - second) < 1e-5);
        Assert.Equal(16, values.Count(v => v.Key.StartsWith("daqifi_digital_input", StringComparison.Ordinal)));
        Assert.DoesNotContain(Read(), v => v.Key.StartsWith("daqifi_input_volts", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-160: A sensor is there with its name and unit, by the setup of the file that runs, and the volts stay")]
    public async Task A_sensor_is_there_with_its_name_and_unit()
    {
        Engine.SetSensor(SensorTests.Oven());
        await Engine.StartAsync(Plan() with { WithoutCard = true }, default);
        Engine.SetSensor(SensorTests.Oven(top: 400) with { Name = "Later" });

        var values = Read();

        var sensor = Assert.Single(values, v => v.Key.StartsWith("daqifi_sensor_value", StringComparison.Ordinal));
        Assert.EndsWith("input=\"AI5\",sensor=\"Oven 2\",unit=\"°C\"}", sensor.Key);
        Assert.Equal((values[Input("volts", "AI5")] - 1) * 50, sensor.Value, 6);
        await Engine.StopAsync(default);
        Assert.DoesNotContain(Read(), v => v.Key.StartsWith("daqifi_sensor_value", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-129: A board that is out of reach gives no old values")]
    public async Task A_board_out_of_reach_gives_no_old_values()
    {
        await Engine.StartAsync(Plan() with { WithoutCard = true }, default);
        Assert.Contains(Read(), v => v.Key.StartsWith("daqifi_input_volts", StringComparison.Ordinal));
        _isBoardGone = true;
        await _board.DisposeAsync();
        await EventuallyAsync(() => Task.FromResult(Engine.View().Values is null));
        await Engine.TickAsync(default);

        var names = Read().Where(v => v.Key.Contains("id=\"1\"", StringComparison.Ordinal)).ToDictionary(v => v.Key[..v.Key.IndexOf('{')] is var n && n == "daqifi_recordings" ? v.Key : n, v => v.Value);

        Assert.Equal(0, names["daqifi_board_online"]);
        Assert.Equal(1, names["daqifi_recording_wanted"]);
        Assert.Contains("daqifi_board_last_contact_timestamp_seconds", names);
        Assert.DoesNotContain("daqifi_recording_running", names);
        Assert.DoesNotContain("daqifi_board_battery_ratio", names);
        Assert.DoesNotContain("daqifi_input_volts", names);
    }

    private static RecordingPlan Plan() => TestSetup.Plan() with { RateHz = 100 };

    private static string Input(string kind, string name) => $"daqifi_input_{kind}{{id=\"1\",board=\"Board 1\",input=\"{name}\"}}";

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private MonitorEngine Engine => Fleet.Stations[0].Engine;

    private Dictionary<string, double> Read() => ValuesText.Write(Fleet.Stations).Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Where(l => !l.StartsWith('#')).ToDictionary(l => l[..l.LastIndexOf(' ')], l => Number(l[(l.LastIndexOf(' ') + 1)..]));

    private string Url(string path) => $"{_app.Urls.First()}/{path}";

    private async Task StartAsync()
    {
        _app = await MonitorApp.CreateAsync(new MonitorOptions { Port = 0, DataFolder = _folder }, new ListFinder());
        await _app.StartAsync();
    }

    private async Task<string> TurnOnAsync(bool forOthers = false)
    {
        var answer = await _page.PostAsJsonAsync(Url("api/values"), new { IsOn = true, Port = _port, ForOthers = forOthers });
        answer.EnsureSuccessStatusCode();
        return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    private Task<HttpResponseMessage> AskAsync(string? token, string path = "/metrics", string method = "GET")
    {
        var request = new HttpRequestMessage(new HttpMethod(method), $"http://127.0.0.1:{_port}{path}");
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        return _prometheus.SendAsync(request);
    }

    private static async Task EventuallyAsync(Func<Task<bool>> isTrue)
    {
        for (var i = 0; i < 500; i++)
        {
            try
            {
                if (await isTrue())
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not open yet.
            }

            await Task.Delay(20);
        }

        Assert.Fail("It did not happen.");
    }

    /// <summary>The address of this computer in its network, as another one would use it.</summary>
    internal static IPAddress? AddressHere() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(a => a.Address)
        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

    internal static int FreePort()
    {
        using var listener = SimulatedBoard.ListenOnFreePort();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
