using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Monitor.Tests;

/// <summary>Does what the draft firmware does (docs/DIAL_OUT.md there), and connects the server to a simulated board.</summary>
internal sealed class CallingBoard(int door, string key, SimulatedBoard board) : IDisposable
{
    public const string Serial = "1234";

    private readonly TcpClient _server = new();
    private readonly TcpClient _board = new();

    public string? ServerNonce { get; private set; }

    /// <summary>Whether both sides know now that the other has the key.</summary>
    public async Task<bool> CallAsync(string path = "/link/board", string? answer = null)
    {
        await _server.ConnectAsync(IPAddress.Loopback, door);
        await SendAsync($"GET {path} HTTP/1.1\r\nHost: monitor.example.com\r\nConnection: Upgrade\r\nUpgrade: daqifi-scpi\r\n\r\n");
        if (await LineAsync() is not "HTTP/1.1 101 Switching Protocols")
        {
            return false;
        }

        while (await LineAsync() is not "")
        {
        }

        ServerNonce = (await LineAsync())!["DAQIFI-LINK 1 ".Length..];
        var secret = Convert.FromHexString(key);
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await SendAsync((answer ?? $"{Serial} {nonce} {BoardDoor.Proof(secret, "board", Serial, ServerNonce, nonce)}") + "\r\n");
        if (await LineAsync() != $"OK {BoardDoor.Proof(secret, "server", Serial, ServerNonce, nonce)}")
        {
            return false;
        }

        await _board.ConnectAsync(IPAddress.Loopback, board.Port);
        _ = JoinAsync(_server.GetStream(), _board.GetStream());
        _ = JoinAsync(_board.GetStream(), _server.GetStream());
        return true;
    }

    /// <summary>Whether the server has ended the connection.</summary>
    public async Task<bool> IsClosedAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            if (!_server.Connected || (_server.Client.Poll(0, SelectMode.SelectRead) && _server.Available == 0))
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }

    public void Dispose()
    {
        _server.Dispose();
        _board.Dispose();
    }

    private async Task JoinAsync(Stream from, Stream to)
    {
        try
        {
            await from.CopyToAsync(to);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }

        Dispose();
    }

    private Task SendAsync(string text) => _server.GetStream().WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();

    private async Task<string?> LineAsync()
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (await _server.GetStream().ReadAsync(one).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) == 1)
        {
            if (one[0] == (byte)'\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            line.Append((char)one[0]);
        }

        return null;
    }
}

public sealed class BoardDoorTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("monitor-door-").FullName;
    private readonly SimulatedBoard _board = new();
    private WebApplication _app = null!;
    private string _key = "";
    private int _door;

    private MonitorEngine Engine => _app.Services.GetRequiredService<MonitorEngine>();

    public async Task InitializeAsync()
    {
        var options = new MonitorOptions { Port = 0, Door = 0, DataFolder = _folder };
        MonitorApp.SetUpDoor(options, TextWriter.Null);
        _key = PrivateFile.Read<BoardKey>(Path.Combine(_folder, "board-key.json"))!.Key;
        _app = await MonitorApp.CreateAsync(options, new ListFinder());
        await _app.StartAsync();
        _door = new Uri(_app.Urls.Last()).Port;
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _board.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact(DisplayName = "INV-064: A board that calls in records, and its file arrives over its own connection")]
    public async Task A_board_that_calls_in_records_and_its_file_arrives()
    {
        using var caller = new CallingBoard(_door, _key, _board);
        Assert.True(await caller.CallAsync());
        await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 1);
        Assert.Equal(BoardDoor.Host, (await Engine.FindBoardsAsync(default)).Single().Host);

        await Engine.ConnectAsync(BoardDoor.Host, 0, default);
        await Engine.StartAsync(TestSetup.Plan() with { RateHz = 100 }, default);
        await Task.Delay(300);
        await Engine.StopAsync(default);

        Assert.Null(Engine.View().Problem);
        var recording = Assert.Single(Directory.GetFiles(Path.Combine(_folder, "recordings"), "*.bin"));
        Assert.Contains(_board.Files.Values, content => content.SequenceEqual(File.ReadAllBytes(recording)));
    }

    /// <summary>
    /// The draft code of the firmware itself, on this computer. Set FIRMWARE_CALLER to the program that
    /// `make run_dial_out_client` builds in tests/host of the firmware.
    /// </summary>
    [Fact(DisplayName = "INV-064, INV-067: The code of the firmware logs in, records and calls again")]
    public async Task The_code_of_the_firmware_logs_in_records_and_calls_again()
    {
        if (Environment.GetEnvironmentVariable("FIRMWARE_CALLER") is not { } program)
        {
            return;
        }

        using var caller = Process.Start(program, ["127.0.0.1", $"{_door}", _key, CallingBoard.Serial, $"{_board.Port}"]);
        try
        {
            await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 1);
            await Engine.ConnectAsync(BoardDoor.Host, 0, default);
            await Engine.StartAsync(TestSetup.Plan() with { RateHz = 1000 }, default);
            await Task.Delay(3000);
            await Engine.StopAsync(default);
            var recording = Assert.Single(Directory.GetFiles(Path.Combine(_folder, "recordings"), "*.bin"));
            Assert.Contains(_board.Files.Values, content => content.SequenceEqual(File.ReadAllBytes(recording)));

            // The connection breaks off. The firmware waits 5 seconds and comes again.
            _app.Services.GetRequiredService<BoardDoor>().Take().GiveBack(false);
            await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 0);
            await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 1);
            await Engine.TickAsync(default);
            Assert.Null(Engine.View().Problem);
        }
        finally
        {
            caller.Kill();
        }
    }

    [Fact(DisplayName = "INV-064: Without the key, nobody gets in, and nobody learns the proof of the server")]
    public async Task Without_the_key_nobody_gets_in()
    {
        using var stranger = new CallingBoard(_door, new string('0', 64), _board);
        Assert.False(await stranger.CallAsync());
        Assert.True(await stranger.IsClosedAsync());

        foreach (var answer in new[] { "", "1234", $"1234 {new string('0', 32)} {new string('0', 64)}", new string('x', 5000) })
        {
            using var other = new CallingBoard(_door, _key, _board);
            Assert.False(await other.CallAsync(answer: answer));
        }

        Assert.Empty(await Engine.FindBoardsAsync(default));
        var fault = await Assert.ThrowsAsync<MonitorException>(() => Engine.ConnectAsync(BoardDoor.Host, 0, default));
        Assert.Contains("has not connected", fault.Message);
    }

    [Fact(DisplayName = "INV-064: A login that someone recorded does not work again")]
    public async Task A_login_that_someone_recorded_does_not_work_again()
    {
        var secret = Convert.FromHexString(_key);
        var nonce = new string('1', 32);
        using var first = new CallingBoard(_door, _key, _board);
        await first.CallAsync(answer: "wait");
        var recorded = $"{CallingBoard.Serial} {nonce} {BoardDoor.Proof(secret, "board", CallingBoard.Serial, first.ServerNonce!, nonce)}";

        using var again = new CallingBoard(_door, _key, _board);
        await again.CallAsync(answer: recorded);

        Assert.NotEqual(first.ServerNonce, again.ServerNonce);
        Assert.True(await again.IsClosedAsync());
    }

    [Fact(DisplayName = "INV-064: The proofs are the ones of the firmware")]
    public void The_proofs_are_the_ones_of_the_firmware()
    {
        // The same values are in tests/host/test_dial_out.c of the firmware.
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        string Proof(string side) => BoardDoor.Proof(key, side, "1234567890123456789", "00112233445566778899aabbccddeeff", "a0a1a2a3a4a5a6a7a8a9aaabacadaeaf");

        Assert.Equal("d42aa266044c1a87b7300abfd96a09ef5291bb80b29977e0f19025b066a81a51", Proof("board"));
        Assert.Equal("7943a71d4fffe926c7889ddebaf9f0e91a25a5ede659570c538d1f4d6a240575", Proof("server"));
    }

    [Fact(DisplayName = "INV-065: The port for the board has no page, and only this computer reaches it")]
    public async Task The_port_for_the_board_has_no_page()
    {
        Assert.All(_app.Urls, url => Assert.StartsWith("http://127.0.0.1:", url));
        using var http = new HttpClient();
        foreach (var path in new[] { "/", "/api/state", "/link/board" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{_door}{path}")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(_app.Urls.First())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(_app.Urls.First() + "/link/board")).StatusCode);
    }

    [Fact(DisplayName = "INV-066: A board that comes again replaces its earlier connection")]
    public async Task A_board_that_comes_again_replaces_its_earlier_connection()
    {
        using var before = new CallingBoard(_door, _key, _board);
        Assert.True(await before.CallAsync());
        await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 1);

        await using var other = new SimulatedBoard();
        using var after = new CallingBoard(_door, _key, other);
        Assert.True(await after.CallAsync());

        Assert.True(await before.IsClosedAsync());
        await Engine.ConnectAsync(BoardDoor.Host, 0, default);
        Assert.Contains("*IDN?", other.Commands);
    }

    [Fact(DisplayName = "INV-067: After a download that broke off, the connection ends, and the board can come again")]
    public async Task After_a_download_that_broke_off_the_connection_ends()
    {
        using var caller = new CallingBoard(_door, _key, _board);
        Assert.True(await caller.CallAsync());
        await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 1);
        await Engine.ConnectAsync(BoardDoor.Host, 0, default);
        await Engine.StartAsync(TestSetup.Plan() with { RateHz = 100 }, default);
        await Task.Delay(300);
        _board.CutDownloads.Enqueue(10);
        try
        {
            await Engine.StopAsync(default);
        }
        catch (MonitorException)
        {
            // The recording stopped. Its file comes with the next look.
        }

        Assert.True(await caller.IsClosedAsync());
        await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 0);

        using var again = new CallingBoard(_door, _key, _board);
        Assert.True(await again.CallAsync());
        await UntilAsync(async () =>
        {
            await Engine.TickAsync(default);
            return Directory.GetFiles(Path.Combine(_folder, "recordings"), "*.bin").Length == 1;
        });
    }

    [Fact(DisplayName = "INV-067: When the disk refuses a part of a file, the connection ends, because the rest still comes")]
    public async Task When_the_disk_refuses_a_part_of_a_file_the_connection_ends()
    {
        _board.AddRecording(DateTimeOffset.Now.AddHours(-3), TimeSpan.FromHours(1), [0, 1, 2], 10);
        var path = _board.Files.Keys.Single(k => k.EndsWith(".bin", StringComparison.Ordinal));
        Assert.True(_board.Files[path].Length > 100_000);
        using var caller = new CallingBoard(_door, _key, _board);
        Assert.True(await caller.CallAsync());
        await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 1);
        var door = _app.Services.GetRequiredService<BoardDoor>();

        await using (var session = await BoardSession.OpenAsync(door, default))
        {
            await Assert.ThrowsAsync<IOException>(() => new Board(session).DownloadAsync(path, new FullDisk(), null, default));
        }

        Assert.True(await caller.IsClosedAsync());
    }

    [Fact(DisplayName = "INV-067: A refused question leaves the connection as it is")]
    public async Task A_refused_question_leaves_the_connection_as_it_is()
    {
        using var caller = new CallingBoard(_door, _key, _board);
        Assert.True(await caller.CallAsync());
        await UntilAsync(async () => (await Engine.FindBoardsAsync(default)).Count == 1);
        var door = _app.Services.GetRequiredService<BoardDoor>();

        for (var i = 0; i < 2; i++)
        {
            await using var session = await BoardSession.OpenAsync(door, default);
            await Assert.ThrowsAsync<BoardRefusedException>(() => new Board(session).DownloadAsync("none.bin", Stream.Null, null, default));
            await Assert.ThrowsAsync<BoardRefusedException>(() => session.AskAsync("SYST:NONE?", default));
        }
    }

    private sealed class FullDisk : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("There is not enough space on the disk.");
    }

    [Fact(DisplayName = "INV-063: Each setup makes a new key, and only the owner of the account can read it")]
    public async Task Each_setup_makes_a_new_key()
    {
        var options = new MonitorOptions { Port = 0, Door = 0, DataFolder = Path.Combine(_folder, "other") };
        var fault = await Assert.ThrowsAsync<MonitorException>(() => MonitorApp.CreateAsync(options, new ListFinder()));
        Assert.Contains("--door-setup", fault.Message);

        var (first, second) = (new StringWriter(), new StringWriter());
        MonitorApp.SetUpDoor(options, first);
        MonitorApp.SetUpDoor(options, second);

        var file = Path.Combine(options.Folder, "board-key.json");
        var key = PrivateFile.Read<BoardKey>(file)!.Key;
        Assert.Equal(64, key.Length);
        Assert.Contains(key, second.ToString());
        Assert.DoesNotContain(key, first.ToString());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> isSo)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await isSo())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("It did not happen within 10 seconds.");
    }
}
