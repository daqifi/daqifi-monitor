using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Monitor.Tests;

/// <summary>A monitor with two boards, and the server that it sends to.</summary>
public sealed class WebFleetTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-web-fleet-").FullName;
    private readonly SimulatedBoard _one = new() { SerialNumber = 1001 };
    private readonly SimulatedBoard _two = new() { SerialNumber = 1002 };
    private readonly HttpClient _owner = new();
    private readonly HttpClient _beside = new();
    private WebApplication _web = null!;
    private WebApplication _monitor = null!;

    public async Task InitializeAsync()
    {
        var web = new MonitorOptions { Web = true, Port = 0, DataFolder = Path.Combine(_folder, "web") };
        var output = new StringWriter();
        WebApp.SetUp(web, new StringReader("a long password\n\n"), output);
        _web = WebApp.Create(web, new AlertList());
        await _web.StartAsync();
        _owner.BaseAddress = new Uri(_web.Urls.First());
        _owner.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        (await _owner.PostAsJsonAsync("api/login", new { password = "a long password" })).EnsureSuccessStatusCode();

        var beside = new MonitorOptions { Port = 0, DataFolder = Path.Combine(_folder, "beside") };
        var key = output.ToString().Split('\n').Select(l => l.Trim()).Single(l => l.Length == 64);
        PrivateFile.Write(MonitorApp.LinkPath(beside), new WebLink(_web.Urls.First(), key));
        var often = TimeSpan.FromMilliseconds(100);
        _monitor = await MonitorApp.CreateAsync(beside, new ListFinder(), lookEvery: often, reportEvery: often, awake: new KeepAwake());
        await _monitor.StartAsync();
        _beside.BaseAddress = new Uri(_monitor.Urls.First());
        _beside.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
        await PostAsync("api/board", new { host = "127.0.0.1", port = _one.Port });
        await PostAsync("api/fleet", new { host = "127.0.0.1", port = _two.Port, name = "Greenhouse" });
    }

    public async Task DisposeAsync()
    {
        _owner.Dispose();
        _beside.Dispose();
        await _monitor.StopAsync();
        await _monitor.DisposeAsync();
        await _web.StopAsync();
        await _web.DisposeAsync();
        await _one.DisposeAsync();
        await _two.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact(DisplayName = "INV-116: The web version has each board apart, and a removed one is no longer there")]
    public async Task The_web_version_has_each_board_apart()
    {
        await PostAsync("at/2/api/start", TestSetup.Plan() with { Label = "Tomatoes" });
        await Task.Delay(300);
        await PostAsync("at/2/api/stop");

        await WaitUntilAsync(async () => await CountAsync("at/2/") == 1);
        Assert.Equal(0, await CountAsync(""));
        Assert.Equal(["Board 1", "Greenhouse"], (await FleetAsync()).Select(b => b.GetProperty("name").GetString()!));

        var name = (await StateAsync("at/2/")).GetProperty("recordings")[0].GetProperty("name").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync($"api/recordings/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _owner.GetAsync($"at/2/api/recordings/{name}")).StatusCode);
        var share = await _owner.PostAsJsonAsync($"at/2/api/recordings/{name}/share", new { days = 7 });
        var link = (await share.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("path").GetString();
        using var visitor = new HttpClient { BaseAddress = _owner.BaseAddress };
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"{link}data")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.GetAsync("at/2/api/state")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.GetAsync("at/3/api/state")).StatusCode);

        await PostAsync("at/2/api/remove");

        await WaitUntilAsync(async () => (await FleetAsync()).Length == 1);
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync("at/2/api/state")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"{link}data")).StatusCode);
        Assert.True(File.Exists(Path.Combine(_folder, "web", "boards", "2", "recordings", name!)));
    }

    [Fact(DisplayName = "INV-118: A late report brings no removed board back, also after a restart of the server")]
    public void A_late_report_brings_no_removed_board_back()
    {
        var data = Path.Combine(_folder, "late");
        WebReport Report(string origin, long revision, params NamedBoard[] boards) =>
            new(_monitor.Services.GetRequiredService<Fleet>().Stations[0].Engine.View(), [], Fleet: new(origin, revision, boards));
        NamedBoard one = new(1, "Board 1"), two = new(2, "Greenhouse");
        var fleet = new WebFleet(data, new AlertList(), TimeProvider.System);
        fleet.Take(2, Report("a", 1, one, two));
        fleet.Take(1, Report("a", 2, one));

        Assert.Empty(fleet.Take(2, Report("a", 1, one, two)).Missing);
        Assert.Equal([one], fleet.Stations.Select(s => s.Board));

        fleet = new WebFleet(data, new AlertList(), TimeProvider.System);
        fleet.Take(1, Report("a", 1, one, two));
        Assert.Equal([one], fleet.Stations.Select(s => s.Board));

        // The owner added it again. And a new installation starts to count anew.
        fleet.Take(2, Report("a", 3, one, two));
        Assert.Equal([one, two], fleet.Stations.Select(s => s.Board));
        fleet.Take(1, Report("b", 0, one));
        Assert.Equal([one], fleet.Stations.Select(s => s.Board));
    }

    private async Task PostAsync(string path, object? body = null)
    {
        for (var i = 0; ; i++)
        {
            var answer = await _beside.PostAsJsonAsync(path, body ?? new { });
            if (answer.IsSuccessStatusCode)
            {
                return;
            }

            Assert.True(i < 50, $"{path}: {await answer.Content.ReadAsStringAsync()}");
            await Task.Delay(100);
        }
    }

    private Task<JsonElement> StateAsync(string at) => _owner.GetFromJsonAsync<JsonElement>(at + "api/state");

    private async Task<int> CountAsync(string at) =>
        await _owner.GetAsync(at + "api/state") is { IsSuccessStatusCode: true } answer
            ? (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recordings").GetArrayLength()
            : 0;

    private async Task<JsonElement[]> FleetAsync() => (await _owner.GetFromJsonAsync<JsonElement>("api/fleet")).EnumerateArray().ToArray();

    private static async Task WaitUntilAsync(Func<Task<bool>> isTrue)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await isTrue())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("It did not happen.");
    }
}
