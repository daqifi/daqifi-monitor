using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Monitor.Tests;

public sealed class FleetTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-fleet-").FullName;
    private readonly SimulatedBoard _one = new() { SerialNumber = 1001 };
    private readonly SimulatedBoard _two = new() { SerialNumber = 1002 };
    private readonly ListFinder _finder = new();
    private readonly Messages _messages = new();
    private HttpClient _client = null!;
    private WebApplication _app = null!;

    private MonitorEngine Engine => _app.Services.GetRequiredService<Fleet>().Stations[0].Engine;

    public async Task InitializeAsync()
    {
        await StartAsync();
        await PostAsync("api/board", new { host = "127.0.0.1", port = _one.Port });
    }

    public async Task DisposeAsync()
    {
        await StopAsync();
        await _one.DisposeAsync();
        await _two.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact(DisplayName = "INV-105, INV-111: Two boards record side by side, and a stop reaches only the board that it names")]
    public async Task Two_boards_record_side_by_side()
    {
        var id = await AddAsync(_two, "Greenhouse");
        await PostAsync("api/start", TestSetup.Plan() with { Label = "First" });
        await PostAsync($"at/{id}/api/start", TestSetup.Plan() with { Label = "Second", Channels = [1] });
        Assert.True(_one.Streaming && _two.Streaming);

        await PostAsync($"at/{id}/api/stop");
        await WaitUntilAsync(async () => (await StateAsync($"at/{id}/")).GetProperty("recordings").GetArrayLength() == 1);

        Assert.True(_one.Streaming);
        Assert.False(_two.Streaming);
        Assert.Equal("Second", (await StateAsync($"at/{id}/")).GetProperty("recordings")[0].GetProperty("label").GetString());
        Assert.Equal(0, (await StateAsync("")).GetProperty("recordings").GetArrayLength());
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_folder, "recordings"), "*.bin"));
    }

    /// <summary>In real time, because the samples have to go on while the monitor connects again.</summary>
    [Theory(DisplayName = "INV-076: Over WiFi, a board that sends its samples to the next connection is recorded again")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_board_that_sends_its_samples_to_the_next_connection_is_recorded_again(bool monitorRestarts)
    {
        await PostAsync("api/start", TestSetup.Plan() with { WithoutCard = true, RateHz = 1000 });
        var first = Engine.View().Current!.Name;

        _one.CutConnection();
        if (monitorRestarts)
        {
            await StopAsync();
            await StartAsync();
        }

        await TestSetup.Eventually(() => Engine.View() is { LiveRows: > 0, Current: { } current } && current.Name != first);
        Assert.NotEqual(first, Engine.View().Current!.Name);
        Assert.Null(Engine.View().Problem);
        await TestSetup.Eventually(() => Engine.View().Events.Any(e => e.Text == $"The recording goes on in the new file {Engine.View().Current!.Name}."));
    }

    [Fact(DisplayName = "INV-005: Over WiFi, the stream of another program after a broken connection goes on")]
    public async Task The_stream_of_another_program_over_wifi_goes_on()
    {
        await PostAsync("api/start", TestSetup.Plan() with { WithoutCard = true, RateHz = 1000 });
        _one.StreamTo(1);
        _one.CutConnection();

        await TestSetup.Eventually(() => Engine.View().Current is { IsInDoubt: true });

        Assert.True(Engine.View().Current!.IsInDoubt);
        Assert.True(_one.Streaming);
        Assert.DoesNotContain("SYST:STR:STOP", _one.Commands);
    }

    [Fact(DisplayName = "INV-105: A board that says nothing does not hold up the other one")]
    public async Task A_silent_board_does_not_hold_up_the_other_one()
    {
        var id = await AddAsync(_two, null);
        await PostAsync($"at/{id}/api/start", TestSetup.Plan());
        await _one.GoOfflineAsync();

        await PostAsync($"at/{id}/api/collect");

        await WaitUntilAsync(async () => (await StateAsync($"at/{id}/")).GetProperty("recordings").GetArrayLength() == 1);
        Assert.True(_two.Streaming);
        await WaitUntilAsync(async () => (await FleetAsync())[0].GetProperty("problem").ValueKind == JsonValueKind.String);
        Assert.Equal(JsonValueKind.Null, (await FleetAsync())[1].GetProperty("problem").ValueKind);
    }

    [Fact(DisplayName = "INV-106, INV-110: After a restart all boards are here, and the first one is where an older version has it")]
    public async Task After_a_restart_all_boards_are_here()
    {
        var id = await AddAsync(_two, "Greenhouse");
        await PostAsync($"at/{id}/api/start", TestSetup.Plan());

        await StopAsync();
        await StartAsync();

        var fleet = await FleetAsync();
        Assert.Equal(["Board 1", "Greenhouse"], fleet.EnumerateArray().Select(b => b.GetProperty("name").GetString()!));
        Assert.Equal(JsonValueKind.Null, fleet[0].GetProperty("plan").ValueKind);
        Assert.Equal(10, fleet[1].GetProperty("plan").GetProperty("rateHz").GetInt32());
        Assert.EndsWith(Serial(_one), new StateStore(Path.Combine(_folder, "monitor.json")).Load().Serial);
        Assert.EndsWith(Serial(_two), new StateStore(Path.Combine(_folder, "boards", $"{id}", "monitor.json")).Load().Serial);
    }

    [Fact(DisplayName = "INV-107: A board that is here already is refused, also at another address")]
    public async Task A_board_that_is_here_already_is_refused()
    {
        var id = await AddAsync(_two, "Greenhouse");

        Assert.Contains("already, as Greenhouse", await RefusalAsync("api/fleet", new { host = "127.0.0.1", port = _two.Port }));
        Assert.Contains("already, as Board 1", await RefusalAsync("api/fleet", new { host = "localhost", port = _one.Port }));
        Assert.Contains("already, as Board 1", await RefusalAsync($"at/{id}/api/board", new { host = "localhost", port = _one.Port }));
        Assert.Equal("127.0.0.1", (await FleetAsync())[1].GetProperty("host").GetString());
        Assert.Equal(2, (await FleetAsync()).GetArrayLength());
    }

    [Fact(DisplayName = "INV-108: A board that does not answer leaves nothing behind")]
    public async Task A_board_that_does_not_answer_leaves_nothing_behind()
    {
        await _two.GoOfflineAsync();

        Assert.Contains("No board answers", await RefusalAsync("api/fleet", new { host = "127.0.0.1", port = _two.Port }));

        Assert.Equal(1, (await FleetAsync()).GetArrayLength());
        Assert.False(Directory.Exists(Path.Combine(_folder, "boards", "2")));
    }

    [Fact(DisplayName = "INV-111: A request for a board that is gone reaches no other board")]
    public async Task A_request_for_a_board_that_is_gone_reaches_no_other_board()
    {
        await PostAsync("api/start", TestSetup.Plan());

        foreach (var board in new[] { "2", "0", "01", "x" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync($"at/{board}/api/stop", null)).StatusCode);
        }

        Assert.True(_one.Streaming);
    }

    [Fact(DisplayName = "INV-111: An address without a board means board 1, and never the board that is the first one now")]
    public async Task An_address_without_a_board_means_board_1()
    {
        var id = await AddAsync(_two, "Greenhouse");
        await PostAsync($"at/{id}/api/start", TestSetup.Plan());
        await PostAsync("at/1/api/remove");

        // A page that was opened before still has the old address.
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync("api/stop", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("api/state")).StatusCode);

        Assert.True(_two.Streaming);
        Assert.Equal(1, (await FleetAsync()).GetArrayLength());
    }

    [Fact(DisplayName = "INV-112: An alert names its board when there are several")]
    public async Task An_alert_names_its_board()
    {
        var id = await AddAsync(_two, "Greenhouse");
        await PostAsync($"at/{id}/api/start", TestSetup.Plan());
        await _two.GoOfflineAsync();
        await WaitUntilAsync(async () => (await FleetAsync())[1].GetProperty("problem").ValueKind == JsonValueKind.String);

        _messages.Time.Pass(TimeSpan.FromMinutes(16));

        await WaitUntilAsync(() => Task.FromResult(_messages.Texts.Any(t => t.StartsWith("DAQiFi Monitor, Greenhouse: no contact", StringComparison.Ordinal))));
    }

    [Fact(DisplayName = "INV-113, INV-114, INV-115: A removed board keeps its recordings, and has them again when it comes back")]
    public async Task A_removed_board_keeps_its_recordings()
    {
        var id = await AddAsync(_two, "Greenhouse");
        await PostAsync($"at/{id}/api/start", TestSetup.Plan());
        Assert.Contains("Stop the recording", await RefusalAsync($"at/{id}/api/remove"));
        await PostAsync($"at/{id}/api/stop");
        await WaitUntilAsync(async () => (await StateAsync($"at/{id}/")).GetProperty("recordings").GetArrayLength() == 1);
        await WaitUntilAsync(async () => (await FleetAsync())[1].GetProperty("activity").ValueKind == JsonValueKind.Null);

        var answer = await PostAsync($"at/{id}/api/remove");

        Assert.Single(Directory.EnumerateFiles(answer.GetProperty("folder").GetString()!, "*.bin"));
        Assert.Equal(1, (await FleetAsync()).GetArrayLength());
        Assert.Contains("only board", await RefusalAsync("api/remove"));

        Assert.Equal(id, await AddAsync(_two, null));
        Assert.Equal("Greenhouse", (await FleetAsync())[1].GetProperty("name").GetString());
        Assert.Equal(1, (await StateAsync($"at/{id}/")).GetProperty("recordings").GetArrayLength());
        Assert.False(Directory.Exists(Path.Combine(_folder, "boards", "3")));
    }

    [Fact(DisplayName = "INV-192: A board is removed during a check of its inputs")]
    public async Task A_board_is_removed_during_a_check_of_its_inputs()
    {
        var id = await AddAsync(_two, "Greenhouse");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"at/{id}/api/inputs") { Headers = { { MonitorApp.RequestHeader, "1" } } };
        using var check = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var lines = new StreamReader(await check.Content.ReadAsStreamAsync());
        Assert.Contains("inputs", await lines.ReadLineAsync());

        await PostAsync($"at/{id}/api/remove");

        Assert.Contains("something else", await lines.ReadToEndAsync());
        Assert.Equal(1, (await FleetAsync()).GetArrayLength());
    }

    [Fact(DisplayName = "INV-109: No look at a board on USB comes between a search and its port")]
    public async Task No_look_comes_between_a_search_and_a_port()
    {
        // Only the name of the port makes it a board on USB here. The look fails, and it is the look that counts.
        await StopAsync();
        var store = new StateStore(Path.Combine(_folder, "monitor.json"));
        store.Save(store.Load() with { Host = "/dev/ttyNOTHING" });
        await StartAsync();
        var looks = 0;
        var fleet = (Fleet)_app.Services.GetService(typeof(Fleet))!;
        _finder.Searching = async () =>
        {
            var look = fleet.Stations[0].Engine.TickAsync(default);
            await Task.Delay(300);
            looks += look.IsCompleted ? 1 : 0;
        };

        await fleet.FindBoardsAsync(default);

        Assert.Equal(0, looks);
    }

    [Fact(DisplayName = "INV-179: A search that is broken off does not end the looks at the board")]
    public async Task A_search_that_is_broken_off_does_not_end_the_looks()
    {
        await StopAsync();
        var store = new StateStore(Path.Combine(_folder, "monitor.json"));
        store.Save(store.Load() with { Host = "/dev/ttyNOTHING" });
        _finder.Searching = () => throw new TaskCanceledException();
        await StartAsync();

        // The port is gone, so the first look searches.
        await WaitUntilAsync(() => Task.FromResult(_finder.Searches == 1));
        await Task.Delay(300);

        Assert.False(_app.Services.GetRequiredService<Fleet>().Stations[0].Running!.Value.Loop.IsCompleted);
    }

    [Fact(DisplayName = "INV-117: Without a search, no other port is opened")]
    public async Task Without_a_search_no_other_port_is_opened()
    {
        await StopAsync();
        var options = MonitorOptions.Parse(["--no-search", "--port", "0", "--data", _folder], out _)!;
        _app = await MonitorApp.CreateAsync(options, _finder, awake: new NoSleep());
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };

        Assert.Equal("[]", await _client.GetStringAsync("api/boards"));
        Assert.Equal(0, _finder.Searches);
    }

    [Fact(DisplayName = "INV-177: The original file comes as it is, also when the folder was given from the current one")]
    public async Task The_original_file_comes_as_it_is()
    {
        var options = MonitorOptions.Parse(["--data", "recordings of today"], out _)!;
        Assert.Equal(Path.Combine(Environment.CurrentDirectory, "recordings of today"), options.DataFolder);

        await StopAsync();
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "recordings")).FullName;
        var original = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(folder, "log_20270101_120000.bin"), original);
        await File.WriteAllTextAsync(
            Path.Combine(folder, "log_20270101_120000.bin.info.json"),
            """{"name":"log_20270101_120000.bin","cardPath":"log_20270101_120000.bin","size":1000,"crc32":"00000000","downloadedAt":"2027-01-01T12:00:00Z"}""");
        options = MonitorOptions.Parse(["--no-search", "--port", "0", "--data", Path.GetRelativePath(Environment.CurrentDirectory, _folder)], out _)!;
        _app = await MonitorApp.CreateAsync(options, _finder, awake: new NoSleep());
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        Assert.Equal(original, await _client.GetByteArrayAsync("api/recordings/log_20270101_120000.bin"));
    }

    private static string Serial(SimulatedBoard board) => board.SerialNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task StartAsync()
    {
        _app = await MonitorApp.CreateAsync(
            new MonitorOptions { Port = 0, DataFolder = _folder }, _finder, _messages.Time, TimeSpan.FromMilliseconds(100), alerts: _messages, awake: new NoSleep());
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        _client.DefaultRequestHeaders.Add(MonitorApp.RequestHeader, "1");
    }

    private async Task StopAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task<int> AddAsync(SimulatedBoard board, string? name) =>
        (await PostAsync("api/fleet", new { host = "127.0.0.1", port = board.Port, name })).GetProperty("id").GetInt32();

    private async Task<JsonElement> PostAsync(string path, object? body = null)
    {
        var answer = await _client.PostAsJsonAsync(path, body ?? new { });
        Assert.True(answer.IsSuccessStatusCode, $"{path}: {await answer.Content.ReadAsStringAsync()}");
        return await answer.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<string> RefusalAsync(string path, object? body = null)
    {
        var answer = await _client.PostAsJsonAsync(path, body ?? new { });
        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
    }

    private Task<JsonElement> StateAsync(string at) => _client.GetFromJsonAsync<JsonElement>(at + "api/state");

    private Task<JsonElement> FleetAsync() => _client.GetFromJsonAsync<JsonElement>("api/fleet");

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

    private sealed class NoSleep : KeepAwake
    {
        public override void Set(bool isOn)
        {
        }
    }

    private sealed class Messages : IAlertSender
    {
        private readonly List<string> _texts = [];

        public ShiftedTime Time { get; } = new();

        public IReadOnlyList<string> Texts
        {
            get
            {
                lock (_texts)
                {
                    return _texts.ToList();
                }
            }
        }

        public Task SendAsync(string text, CancellationToken ct)
        {
            lock (_texts)
            {
                _texts.Add(text);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>The time of the computer, and what the test adds to it.</summary>
    private sealed class ShiftedTime : TimeProvider
    {
        private long _added;

        public void Pass(TimeSpan time) => Interlocked.Add(ref _added, time.Ticks);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _added));
    }
}
