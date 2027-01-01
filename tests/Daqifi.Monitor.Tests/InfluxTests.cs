using System.Globalization;
using System.Net;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Monitor.Tests;

/// <summary>A monitor with a simulated board, and a database that answers like InfluxDB.</summary>
public sealed class InfluxTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-influx-").FullName;
    private readonly SimulatedBoard _board = new();
    private FakeInflux _influx = null!;
    private WebApplication _app = null!;

    private Fleet Fleet => _app.Services.GetRequiredService<Fleet>();

    private MonitorEngine Engine => Fleet.Stations[0].Engine;

    private RecordingLibrary Library => Fleet.Stations[0].Library;

    private InfluxView View => _app.Services.GetRequiredService<InfluxSender>().View;

    private string SettingsPath => Path.Combine(_folder, "influx.json");

    public async Task InitializeAsync()
    {
        _influx = await FakeInflux.StartAsync();
        await StartAsync();
        await Fleet.ConnectAsync(Fleet.Stations[0], "127.0.0.1", _board.Port, default);
    }

    public async Task DisposeAsync()
    {
        // First its writing to the folder has to end.
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _board.DisposeAsync();
        await _influx.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory(DisplayName = "INV-132: A setup that does not work says why, and keeps the earlier one")]
    [InlineData("http://localhost:1", "boards", FakeInflux.Token, "can't be reached")]
    [InlineData(null, "boards", "wrong", "does not accept the token")]
    [InlineData(null, "other", FakeInflux.Token, "does not find")]
    [InlineData("localhost:8086", "boards", FakeInflux.Token, "has to start with")]
    [InlineData(null, "boards", "two words", "without spaces")]
    public async Task A_setup_that_does_not_work_says_why(string? address, string bucket, string token, string reason)
    {
        await SetUpAsync();
        var before = await File.ReadAllTextAsync(SettingsPath);

        var fault = await Assert.ThrowsAsync<MonitorException>(() => SetUpAsync(address, bucket, token));

        Assert.Contains(reason, fault.Message);
        Assert.Equal(before, await File.ReadAllTextAsync(SettingsPath));
    }

    [Fact(DisplayName = "INV-132: The setup leaves nothing in the database, and an empty address ends it")]
    public async Task The_setup_leaves_nothing_in_the_database()
    {
        var text = await SetUpAsync();
        Assert.Contains("accepts the token", text);
        Assert.DoesNotContain("without encryption", text);
        Assert.Empty(_influx.Points);

        await InfluxSetup.RunAsync(new MonitorOptions { DataFolder = _folder }, new StringReader("\n"), new StringWriter());
        Assert.False(File.Exists(SettingsPath));
    }

    [Fact(DisplayName = "INV-134, INV-135: Every sample is in the database once, with its time and its volts")]
    public async Task Every_sample_is_in_the_database_once()
    {
        await SetUpAsync();
        await RestartAsync();
        var from = DateTimeOffset.UtcNow;
        await Engine.StartAsync(TestSetup.Plan() with { RateHz = 1000, WithoutCard = true, Channels = [5, 0], Digital = true }, default);
        await TestSetup.Eventually(() => Engine.View().LiveRows > 1500);
        await Engine.StopAsync(default);
        var until = DateTimeOffset.UtcNow;
        await SentAsync();

        var recording = Assert.Single(Library.List());
        var times = _influx.Times;
        Assert.Equal(await RowsAsync(recording), times.Count);
        Assert.InRange(times[0], from, until);
        Assert.Equal(times.Count - 1, (times[^1] - times[0]).TotalMilliseconds, 0);
        Assert.All(_influx.Points, p =>
        {
            Assert.Equal("daqifi,board=Board\\ 1,id=1", p.Key.Tags);
            Assert.Matches(@"^AI0=-?[\d.E-]+,AI5=-?[\d.E-]+,DIO0=(true|false),(DIO\d+=(true|false),?){15}$", p.Value);
        });

        // The table has the same times and the same volts.
        var table = new StringWriter();
        await Library.WriteCsvAsync(recording, table, default);
        var row = table.ToString().Split('\n')[1].Split(',');
        Assert.Equal(times[0].LocalDateTime, DateTime.Parse(row[0], CultureInfo.InvariantCulture), TimeSpan.FromMilliseconds(1));
        var first = _influx.Points.MinBy(p => p.Key.At).Value.Split(',')[0]["AI0=".Length..];
        Assert.Equal(double.Parse(row[1], CultureInfo.InvariantCulture), double.Parse(first, CultureInfo.InvariantCulture), 6);
    }

    [Theory(DisplayName = "INV-134, INV-170: Each voltage has the name of its own input, also with unused inputs between them")]
    [InlineData(true, new[] { 1, 2 })]
    [InlineData(false, new[] { 1, 2 })]
    [InlineData(true, new[] { 0, 1, 3, 5 })]
    [InlineData(false, new[] { 0, 1, 3, 5 })]
    public async Task Each_voltage_has_the_name_of_its_own_input(bool withoutCard, int[] channels)
    {
        await SetUpAsync();
        await RestartAsync();
        await Engine.StartAsync(TestSetup.Plan() with { RateHz = 1000, WithoutCard = withoutCard, Channels = channels }, default);
        await Task.Delay(200);
        await Engine.StopAsync(default);
        await TestSetup.Eventually(() => Library.List().Count > 0);
        await SentAsync();

        // The table takes the names from the file by another way, so it can check them.
        var table = new StringWriter();
        await Library.WriteCsvAsync(Assert.Single(Library.List()), table, default);
        var lines = table.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["Time", .. channels.Select(c => $"AI{c} (V)")], lines[0].TrimStart('\uFEFF').Split(',')[..(channels.Length + 1)]);
        var sent = _influx.Points.OrderBy(p => p.Key.At).Select(p => p.Value).ToList();
        Assert.Equal(lines.Length - 1, sent.Count);
        // Two inputs of the simulated board can have the same voltage for a moment, but not all the time.
        Assert.Contains(lines.Skip(1), l => l.Split(',')[1..(channels.Length + 1)].Distinct().Count() == channels.Length);
        Assert.All(lines.Skip(1).Zip(sent), pair =>
        {
            var volts = pair.First.Split(',')[1..(channels.Length + 1)];
            Assert.Equal(channels.Select((c, i) => $"AI{c}={volts[i]}"), pair.Second.Split(',').Where(f => f.StartsWith("AI", StringComparison.Ordinal)));
        });
    }

    [Fact(DisplayName = "INV-156, INV-160: A sensor is a field of its own with its name and unit, beside the volts")]
    public async Task A_sensor_is_a_field_of_its_own()
    {
        await SetUpAsync();
        await RestartAsync();
        Engine.SetSensor(SensorTests.Oven() with { Name = "Oven, a=b" });
        await Engine.StartAsync(TestSetup.Plan() with { RateHz = 1000, WithoutCard = true }, default);
        await TestSetup.Eventually(() => Engine.View().LiveRows > 100);
        await Engine.StopAsync(default);
        await SentAsync();

        Assert.NotEmpty(_influx.Points);
        Assert.All(_influx.Points, p =>
        {
            var match = System.Text.RegularExpressions.Regex.Match(p.Value, @"^AI0=[^,]+,AI5=([^,]+),Oven\\,\\ a\\=b\\ \(°C\)=([^,]+)$");
            Assert.True(match.Success, p.Value);
            Assert.Equal((double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) - 1) * 50, double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), 6);
        });
    }

    [Fact(DisplayName = "INV-134, INV-137: After a break, each sample is there once, and a restart sends nothing again")]
    public async Task After_a_break_each_sample_is_there_once()
    {
        await FetchAsync(hoursAgo: 3);
        await SetUpAsync();
        _influx.IsOff = true;
        await RestartAsync();
        await TestSetup.Eventually(() => View.Problem is not null);
        Assert.Contains("can't be reached", View.Problem);
        Assert.Equal(1, View.Waiting);
        Assert.True(Engine.View().Online);

        // The second part of the file does not go through. 7,200 samples are two requests.
        _influx.Refuses.Enqueue(HttpStatusCode.TooManyRequests);
        _influx.Refuses.Enqueue(HttpStatusCode.ServiceUnavailable);
        _influx.Refuses.Enqueue(HttpStatusCode.InternalServerError);
        _influx.IsOff = false;
        await SentAsync();
        Assert.Equal(7200, _influx.Points.Count);

        var writes = _influx.Writes;
        await RestartAsync();
        await Task.Delay(300);
        Assert.Equal(writes, _influx.Writes);
    }

    [Fact(DisplayName = "INV-134, INV-137: When the database goes away between two files, the monitor remembers the first one")]
    public async Task When_the_database_goes_away_the_monitor_remembers_the_first_file()
    {
        await FetchAsync(hoursAgo: 6);
        await FetchAsync(hoursAgo: 3);
        await SetUpAsync();

        // Each file is two requests.
        _influx.EndsAfter = _influx.Writes + 2;
        await RestartAsync();
        await TestSetup.Eventually(() => View.Problem is not null);
        Assert.Equal(1, View.Waiting);
        Assert.Equal(Library.List()[^1].Name, Assert.Single(PrivateFile.Read<SentFiles>(Path.Combine(_folder, "influx-sent.json"))!.Files).Name);

        _influx.EndsAfter = int.MaxValue;
        await SentAsync();
        Assert.Equal(2 * 7200, _influx.Points.Count);
    }

    [Theory(DisplayName = "INV-134, INV-137: A broken entry in the list of sent files holds up nothing")]
    [InlineData("""{"size":1,"crc32":"0"}""")]
    [InlineData("null")]
    public async Task A_broken_entry_in_the_list_of_sent_files_holds_up_nothing(string entry)
    {
        await FetchAsync(hoursAgo: 3);
        await SetUpAsync();
        var target = PrivateFile.Read<InfluxSettings>(SettingsPath)!.Target;
        await File.WriteAllTextAsync(Path.Combine(_folder, "influx-sent.json"), $$"""{"target":"{{target}}","files":[{{entry}},{{entry}}]}""");
        await RestartAsync();

        await SentAsync();

        Assert.Equal(7200, _influx.Points.Count);
    }

    [Theory(DisplayName = "INV-133: Earlier recordings go there only if the owner says so")]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task Earlier_recordings_go_there_only_if_the_owner_says_so(bool all, int files)
    {
        await FetchAsync(hoursAgo: 6);
        await SetUpAsync(all: all);
        await RestartAsync();
        await FetchAsync(hoursAgo: 3);

        await SentAsync();

        Assert.Equal(files * 7200, _influx.Points.Count);
    }

    [Fact(DisplayName = "INV-134, INV-137: A file that is in use is sent later, and holds up no other file")]
    public async Task A_file_that_is_in_use_is_sent_later()
    {
        await FetchAsync(hoursAgo: 6);
        await FetchAsync(hoursAgo: 3);
        await SetUpAsync();
        var oldest = Library.List()[^1];
        await using (new FileStream(Library.PathOf(oldest.Name), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await RestartAsync();
            await TestSetup.Eventually(() => _influx.Points.Count == 7200 && View.Problem is not null);
            Assert.Contains(oldest.Name, View.Problem);
            Assert.Equal(1, View.Waiting);
            Assert.Empty(View.Refused);
        }

        await RestartAsync();
        await SentAsync();
        Assert.Equal(2 * 7200, _influx.Points.Count);
    }

    [Theory(DisplayName = "INV-134, INV-137: Requests get smaller until the server takes them, and one that is never small enough holds up nothing")]
    [InlineData(20_000, 7200)]
    [InlineData(60, 0)]
    public async Task Requests_get_smaller(int maxRequest, int points)
    {
        await FetchAsync(hoursAgo: 6);
        await FetchAsync(hoursAgo: 3);
        _influx.MaxRequest = maxRequest;
        await SetUpAsync();
        await RestartAsync();

        await SentAsync();

        Assert.Equal(2 * points, _influx.Points.Count);
        Assert.Equal(points == 0 ? 2 : 0, View.Refused.Count);

        // Not each of the 14,400 samples by itself.
        Assert.InRange(_influx.Writes, 3, 500);
    }

    [Fact(DisplayName = "INV-137: At a sample that is too large the file ends there, the page says so, and the next file goes there")]
    public async Task At_a_sample_that_is_too_large_the_file_ends()
    {
        await FetchAsync(hoursAgo: 6);
        await FetchAsync(hoursAgo: 3);
        await SetUpAsync();
        await RestartAsync();
        await SentAsync();

        // The values of one sample can need more digits than those of the others.
        _influx.TooLarge = [_influx.Times[1000], _influx.Times[7200 + 2000]];
        _influx.Points.Clear();
        File.Delete(Path.Combine(_folder, "influx-sent.json"));
        await RestartAsync();
        await SentAsync();

        Assert.All(View.Refused, r => Assert.Contains("The rest of the file was not sent.", r));
        Assert.Equal(2, View.Refused.Count);
        Assert.Equal(1000 + 2000, _influx.Points.Count);
    }

    [Fact(DisplayName = "INV-137: A file that the database refuses is named, and the next ones go there")]
    public async Task A_file_that_the_database_refuses_is_named()
    {
        await FetchAsync(hoursAgo: 6);
        await FetchAsync(hoursAgo: 3);
        _influx.KeepsFrom = DateTimeOffset.Now.AddHours(-4);
        await SetUpAsync();
        await RestartAsync();

        await SentAsync();

        Assert.Equal(7200, _influx.Points.Count);
        Assert.Contains("outside retention policy", Assert.Single(View.Refused));
        Assert.Null(View.Problem);
    }

    [Fact(DisplayName = "INV-135, INV-136: A later file has its time by the clock of the board, with the gap before it")]
    public async Task A_later_file_has_its_time_by_the_clock_of_the_board()
    {
        await using var setup = new TestSetup();
        setup.Board.Starting = () => setup.Time.Skip(TimeSpan.FromSeconds(4));
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        var firstRowAt = setup.Board.FirstRowAt;
        await setup.PassMinutesAsync(10);
        setup.Board.FailWrite(TimeSpan.FromSeconds(40));
        await setup.PassMinutesAsync(10);
        await setup.StopAsync();
        await setup.Engine.TickAsync(default);

        var parts = setup.Library.List().GroupBy(r => r.Recording).Single(g => g.Count() == 2).OrderBy(r => r.Name.Length).ToList();
        var first = await TimesAsync(setup.Library, parts[0]);
        var second = await TimesAsync(setup.Library, parts[1]);

        Assert.InRange((second[0] - first[^1]).TotalSeconds, 39, 42);

        // The command to start was 4 seconds earlier.
        Assert.Equal(firstRowAt - TimeSpan.FromSeconds(4), parts[0].StartedAt);
        Assert.Equal(firstRowAt, first[0], TimeSpan.FromSeconds(0.2));
    }

    [Theory(DisplayName = "INV-137: Broken settings do not end the monitor")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"address":"nowhere","organization":"o","bucket":"b","token":"t"}""")]
    [InlineData("""{"address":"http://localhost:1","organization":"o","bucket":"b","token":"t\n"}""")]
    public async Task Broken_settings_do_not_end_the_monitor(string content)
    {
        await File.WriteAllTextAsync(SettingsPath, content);
        await RestartAsync();

        await TestSetup.Eventually(() => View.Problem is not null);

        Assert.Contains("--influx", View.Problem);
        await Task.Delay(200);
        Assert.False(_app.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    private static async Task<List<DateTimeOffset>> TimesAsync(RecordingLibrary library, RecordingInfo file)
    {
        var times = new List<DateTimeOffset>();
        await foreach (var sample in library.ReadAsync(file, default))
        {
            times.Add(sample.At);
        }

        return times;
    }

    private async Task<int> RowsAsync(RecordingInfo file) => (await TimesAsync(Library, file)).Count;

    private Task SentAsync() => TestSetup.Eventually(() =>
        View is { Waiting: 0, Problem: null } && File.Exists(Path.Combine(_folder, "influx-sent.json"))
        && Library.List().All(f => f.Recording is null || f.Health is not null)
        && Library.List().All(f => f.DownloadedAt < (PrivateFile.Read<InfluxSettings>(SettingsPath)!.From ?? default)
                                   || PrivateFile.Read<SentFiles>(Path.Combine(_folder, "influx-sent.json"))!.Files.Any(s => s?.Is(f) == true)));

    /// <summary>A file of another program, with two hours at one sample a second.</summary>
    private async Task FetchAsync(int hoursAgo)
    {
        var before = _board.Files.Keys.ToHashSet();
        _board.AddRecording(DateTimeOffset.Now.AddHours(-hoursAgo), TimeSpan.FromHours(2), [0, 1], 1);
        await Engine.ListCardAsync(default);
        await Engine.FetchAsync(_board.Files.Keys.Single(k => !before.Contains(k)), default);
    }

    private async Task<string> SetUpAsync(string? address = null, string bucket = "boards", string token = FakeInflux.Token, bool all = true)
    {
        var output = new StringWriter();
        await InfluxSetup.RunAsync(
            new MonitorOptions { DataFolder = _folder },
            new StringReader($"{address ?? _influx.Address}\ndaqifi\n{bucket}\n{token}\n{(all ? "y" : "n")}\n"),
            output);
        return output.ToString();
    }

    private async Task StartAsync()
    {
        _app = await MonitorApp.CreateAsync(
            new MonitorOptions { Port = 0, DataFolder = _folder }, new ListFinder(), lookEvery: TimeSpan.FromMilliseconds(100), reportEvery: TimeSpan.FromMilliseconds(50));
        await _app.StartAsync();
    }

    private async Task RestartAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await StartAsync();
    }
}
