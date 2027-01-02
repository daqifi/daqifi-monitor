using System.Collections.Concurrent;
using System.Net.Sockets;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;
using Microsoft.Extensions.Logging;

namespace Daqifi.Monitor.Tests;

internal sealed class ManualTime : TimeProvider
{
    private TimeSpan _ahead;
    private DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private DateTimeOffset _startedAt = new(2026, 12, 31, 11, 0, 0, TimeSpan.Zero);
    private string _start = "first";

    /// <summary>How far the clock of the computer is off.</summary>
    public TimeSpan Off { get; set; }

    /// <summary>Whether the computer says that its clock follows a time server.</summary>
    public bool IsSynced { get; set; } = true;

    /// <summary>How far the clock of the board has run ahead.</summary>
    public TimeSpan BoardAhead { get; set; }

    /// <summary>The time as it is, for the board.</summary>
    public TimeProvider Real => new RealTime(this);

    /// <summary>The time since the computer started.</summary>
    public RunTime Run() => new(_start, _now - _startedAt);

    public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(-7), null, null);

    public override DateTimeOffset GetUtcNow() => _now + Off;

    public void RestartComputer() => (_start, _startedAt) = (_start + " and next", _now);

    public void Pass(TimeSpan time)
    {
        var passed = time < _ahead ? time : _ahead;
        _ahead -= passed;
        _now += time - passed;
    }

    /// <summary>Lets exactly this time pass, also right after a start.</summary>
    public void Skip(TimeSpan time) => _now += time;

    /// <summary>The monitor waits by itself. This time counts for the next one that a test lets pass, so that the sums stay round.</summary>
    public void Wait(TimeSpan time)
    {
        _ahead += time;
        _now += time;
    }

    private sealed class RealTime(ManualTime time) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => time.LocalTimeZone;

        public override DateTimeOffset GetUtcNow() => time._now + time.BoardAhead;
    }
}

internal sealed class ListFinder : IBoardFinder
{
    public List<FoundBoard> Boards { get; } = [];

    public int Searches { get; private set; }

    /// <summary>What happens during a search.</summary>
    public Func<Task> Searching { get; set; } = () => Task.CompletedTask;

    public async Task<IReadOnlyList<FoundBoard>> FindAsync(CancellationToken ct)
    {
        Searches++;
        await Searching();
        return Boards.ToList();
    }
}

/// <summary>A monitor with a simulated board, in a folder of its own. Time stands still until the test lets it pass.</summary>
internal sealed class ListLog : ILogger<MonitorEngine>
{
    private readonly ConcurrentQueue<string> _lines = [];

    public IReadOnlyList<string> Lines => [.. _lines];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _lines.Enqueue(formatter(state, exception));
}

internal sealed class TestSetup : IAsyncDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-test-").FullName;

    /// <summary>The port of the board. It has another name in another USB socket.</summary>
    public string UsbPort { get; set; } = "/dev/ttyTEST";

    public TestSetup(long splitsAt = Monitor.Boards.Board.MaxFileSize, bool isUsb = false, SimulatedModel? model = null)
    {
        Board = new SimulatedBoard(Time.Real) { SplitsAt = splitsAt, IsOnUsb = isUsb, Model = model ?? SimulatedModel.Nyquist1 };
        (Library, Engine) = Open();
    }

    public string StatePath => Path.Combine(_folder, "monitor.json");

    /// <summary>Runs right after each start, before the monitor waits.</summary>
    public Action Started { get; set; } = () => { };

    /// <summary>How many bytes are free on the disk of the computer.</summary>
    public long FreeSpace { get; set; } = 1_000_000_000_000;

    /// <summary>Whether a recording that comes straight here finds no room for its samples. The message has the path, as that of the system.</summary>
    public bool IsDiskFull { get; set; }

    /// <summary>Brings a recording that came straight here to the disk.</summary>
    public Action<FileStream> ToDisk { get; set; } = file => file.Flush(flushToDisk: true);

    /// <summary>What the monitor writes into its log.</summary>
    public ListLog Log { get; } = new();

    /// <summary>After so many readings a check of the inputs ends. Counts from the next start of the monitor.</summary>
    public int CheckMost { get; set; } = 300;

    /// <summary>Runs before each new connection.</summary>
    public Action Opening { get; set; } = () => { };

    public ManualTime Time { get; } = new();
    public ListFinder Finder { get; } = new();
    public SimulatedBoard Board { get; }
    public RecordingLibrary Library { get; private set; }
    public MonitorEngine Engine { get; private set; }

    /// <summary>With the choice to go on after a restart of the computer, so that the tests reach the checks behind it.</summary>
    public static RecordingPlan Plan(int? collectEvery = 60) => new() { Channels = [0, 5], RateHz = 10, CollectEveryMinutes = collectEvery, Label = "Greenhouse", GoesOnAfterRestart = true };

    /// <summary>The monitor starts again: only what is on the disk is left.</summary>
    public void Restart()
    {
        Engine.Dispose();
        (Library, Engine) = Open();
    }

    public Task ConnectAsync() => Engine.ConnectAsync(Board.IsOnUsb ? UsbPort : "127.0.0.1", Board.Port, default);

    /// <summary>Another program. The board closes a new connection until it has noticed the end of the last one.</summary>
    public async Task<BoardSession> SessionAsync()
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return await BoardSession.OpenAsync("127.0.0.1", Board.Port, default);
            }
            catch (BoardUnreachableException) when (i < 50)
            {
                await Task.Delay(20);
            }
        }
    }

    public async Task PassAsync(TimeSpan time)
    {
        Time.Pass(time);
        await Engine.TickAsync(default);
    }

    /// <summary>Stops the recording, and lets the next look copy the files.</summary>
    public async Task StopAsync()
    {
        await Engine.StopAsync(default);
        await Engine.TickAsync(default);
    }

    /// <summary>Cuts the connection during a recording straight to the computer, and waits until the monitor has read to its end.</summary>
    public async Task CutConnectionAsync()
    {
        Board.CutConnection();
        await Eventually(() => Engine.LiveHasEnded);
    }

    /// <summary>One look a minute, as the monitor does it.</summary>
    public async Task PassMinutesAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            await PassAsync(TimeSpan.FromMinutes(1));
            if (Engine.View().LiveRows is not null)
            {
                // The samples of this minute are under way.
                await Eventually(() => Engine.View().LiveRows is null || Board.SentRows <= Engine.View().LiveRows);
            }
        }
    }

    /// <summary>Half a minute, because a busy computer of GitHub needed more than 5 seconds for what takes a moment here.</summary>
    public static async Task Eventually(Func<bool> isTrue)
    {
        for (var i = 0; i < 3000 && !isTrue(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(isTrue());
    }

    public string[] Recordings() => Board.Files.Keys.Where(k => k.EndsWith(".bin", StringComparison.Ordinal)).ToArray();

    public async ValueTask DisposeAsync()
    {
        Engine.Dispose();
        await Board.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private sealed class LiveFile(string path, TestSetup setup) : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            setup.IsDiskFull ? throw new IOException($"No space left on device : '{Name}'") : base.WriteAsync(buffer, cancellationToken);
    }

    private (RecordingLibrary, MonitorEngine) Open()
    {
        var library = new RecordingLibrary(Path.Combine(_folder, "recordings"));
        return (library, new MonitorEngine(
            new StateStore(StatePath), library, Finder, Time, Log)
        {
            Run = Time.Run,
            IsClockSynced = () => Time.IsSynced,
            FreeSpace = () => FreeSpace,
            CreateLive = path => new LiveFile(path, this),
            ToDisk = file => ToDisk(file),
            RetryDelay = TimeSpan.FromMilliseconds(20),
            Wait = (time, _) =>
            {
                Started();
                Time.Wait(time);
                return Task.CompletedTask;
            },
            Open = async (host, port, isOurs, canStream, ct) =>
            {
                Opening();

                // The monitor tries again for some time, but on a busy computer the simulated board can take longer to
                // notice that the last connection has ended. Another program that stays connected is refused as before.
                for (var i = 0; i < 100 && Board.HasClient; i++)
                {
                    await Task.Delay(10, ct);
                }

                if (BoardSession.IsUsb(host) && host != UsbPort)
                {
                    throw new BoardUnreachableException($"No board is at {host}.");
                }

                if (host != UsbPort)
                {
                    return await BoardSession.OpenAsync(host, port, ct, isOurs, canStream);
                }

                // The cable of the simulated board is a TCP connection too, with the rules of a cable.
                var client = new TcpClient();
                try
                {
                    await client.ConnectAsync("127.0.0.1", Board.Port, ct);
                }
                catch (SocketException e)
                {
                    client.Dispose();
                    throw new BoardUnreachableException("No cable.", e);
                }

                return await BoardSession.GreetAsync(client, client.GetStream(), isUsb: true, isOurs, ct);
            },
            PortIsThere = port => port == UsbPort,
            LastWait = TimeSpan.FromMilliseconds(100),
            CheckEvery = TimeSpan.FromMilliseconds(20),
            CheckMost = CheckMost,
        });
    }
}
