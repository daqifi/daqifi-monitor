using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Monitor.Tests;

internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(-7), null, null);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Pass(TimeSpan time) => _now += time;
}

internal sealed class ListFinder : IBoardFinder
{
    public List<FoundBoard> Boards { get; } = [];

    public Task<IReadOnlyList<FoundBoard>> FindAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FoundBoard>>(Boards.ToList());
}

/// <summary>A monitor with a simulated board, in a folder of its own. Time stands still until the test lets it pass.</summary>
internal sealed class TestSetup : IAsyncDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-test-").FullName;

    private readonly long _splitsAt;

    public TestSetup(long splitsAt = Monitor.Boards.Board.MaxFileSize)
    {
        _splitsAt = splitsAt;
        Board = new SimulatedBoard(Time) { SplitsAt = splitsAt };
        (Library, Engine) = Open();
    }

    public ManualTime Time { get; } = new();
    public ListFinder Finder { get; } = new();
    public SimulatedBoard Board { get; }
    public RecordingLibrary Library { get; private set; }
    public MonitorEngine Engine { get; private set; }

    public static RecordingPlan Plan(int? collectEvery = 60) => new() { Channels = [0, 5], RateHz = 10, CollectEveryMinutes = collectEvery, Label = "Greenhouse" };

    /// <summary>The computer starts again: only what is on the disk is left.</summary>
    public void Restart()
    {
        Engine.Dispose();
        (Library, Engine) = Open();
    }

    public Task ConnectAsync() => Engine.ConnectAsync("127.0.0.1", Board.Port, default);

    public async Task<BoardSession> SessionAsync() => await BoardSession.OpenAsync("127.0.0.1", Board.Port, default);

    public async Task PassAsync(TimeSpan time)
    {
        Time.Pass(time);
        await Engine.TickAsync(default);
    }

    public string[] Recordings() => Board.Files.Keys.Where(k => k.EndsWith(".bin", StringComparison.Ordinal)).ToArray();

    public async ValueTask DisposeAsync()
    {
        Engine.Dispose();
        await Board.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private (RecordingLibrary, MonitorEngine) Open()
    {
        var library = new RecordingLibrary(Path.Combine(_folder, "recordings"));
        return (library, new MonitorEngine(
            new StateStore(Path.Combine(_folder, "monitor.json")), library, Finder, Time, NullLogger<MonitorEngine>.Instance)
        {
            RetryDelay = TimeSpan.FromMilliseconds(20),
            SplitsAt = _splitsAt,
        });
    }
}
