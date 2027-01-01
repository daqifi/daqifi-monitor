using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Monitor.Boards;

namespace Daqifi.Monitor.Tests;

public sealed class BoardTests
{
    private static readonly RecordingRequest _request = new([0, 5], true, 10, "log_20261231_050000.bin");

    [Fact(DisplayName = "INV-020: A download is the file of the card byte for byte")]
    public async Task A_download_is_the_file_of_the_card_byte_for_byte()
    {
        await using var setup = new TestSetup();
        var content = new byte[300_000];
        new Random(1).NextBytes(content);
        // The markers of the protocol can also be inside a file.
        Encoding.ASCII.GetBytes("__END_OF_FILE__ OK 3\r\n#SDGET 7\r\n").CopyTo(content, 5000);
        setup.Board.AddFile("DAQiFi/x.bin", content);
        await using var session = await setup.SessionAsync();
        using var target = new MemoryStream();

        var result = await new Board(session).DownloadAsync("DAQiFi/x.bin", target, null, default);

        Assert.Equal(content, target.ToArray());
        Assert.Equal(System.IO.Hashing.Crc32.HashToUInt32(content), result.Crc32);
        // And the connection is still in step.
        Assert.Single(await new Board(session).ListFilesAsync(default));
    }

    [Fact(DisplayName = "INV-002: What an earlier client left unread is skipped")]
    public async Task What_an_earlier_client_left_unread_is_skipped()
    {
        await using var setup = new TestSetup();
        setup.Board.Leftover = [0, 1, 10, 200, 13, 10, .. "0,\"No error\"\r\nDAQIFI> "u8];

        await using var session = await setup.SessionAsync();

        Assert.False((await new Board(session).GetStatusAsync(default)).Recording);
    }

    [Fact(DisplayName = "INV-006, INV-039: While the board records only its state can be asked")]
    public async Task While_the_board_records_only_its_state_can_be_asked()
    {
        await using var setup = new TestSetup();
        await using var session = await setup.SessionAsync();
        var board = new Board(session) { BusyRetryDelay = TimeSpan.FromMilliseconds(1) };
        await board.StartRecordingAsync(_request, default);

        Assert.True((await board.GetStatusAsync(default)).Recording);
        await Assert.ThrowsAsync<BoardRefusedException>(() => board.ListFilesAsync(default));
        await Assert.ThrowsAsync<BoardRefusedException>(() => board.GetSpaceAsync(default));
        // The refusals leave nothing behind.
        Assert.True((await board.GetStatusAsync(default)).Recording);
    }

    [Fact]
    public async Task A_busy_card_is_asked_again()
    {
        await using var setup = new TestSetup();
        setup.Board.AddFile("DAQiFi/x.bin", [1, 2, 3]);
        setup.Board.BusyAnswers = 3;
        await using var session = await setup.SessionAsync();

        var files = await new Board(session) { BusyRetryDelay = TimeSpan.FromMilliseconds(1) }.ListFilesAsync(default);

        Assert.Equal([new CardFile("DAQiFi/x.bin", 3)], files);
    }

    [Fact(DisplayName = "INV-038: A list that was cut short is not taken for the whole card")]
    public async Task A_list_that_was_cut_short_is_not_taken_for_the_whole_card()
    {
        await using var setup = new TestSetup();
        setup.Board.AddFile("DAQiFi/a.bin", [1]);
        setup.Board.AddFile("DAQiFi/b.bin", [1]);
        setup.Board.FailsNextList = true;
        await using var session = await setup.SessionAsync();

        await Assert.ThrowsAsync<BoardRefusedException>(() => new Board(session).ListFilesAsync(default));
    }

    [Fact(DisplayName = "INV-013, INV-014: The name of a file that exists does not start a recording")]
    public async Task The_name_of_a_file_that_exists_does_not_start_a_recording()
    {
        await using var setup = new TestSetup();
        setup.Board.AddFile("DAQiFi/" + _request.FileName, [1, 2, 3]);
        await using var session = await setup.SessionAsync();

        await Assert.ThrowsAsync<BoardRefusedException>(() => new Board(session).StartRecordingAsync(_request, default));

        Assert.False(setup.Board.Streaming);
        Assert.Equal([1, 2, 3], setup.Board.Files["DAQiFi/" + _request.FileName]);
    }

    [Fact(DisplayName = "INV-001: A port with nothing behind it is reported as such")]
    public async Task A_port_with_nothing_behind_it_is_reported_as_such()
    {
        await using var setup = new TestSetup();
        await setup.Board.GoOfflineAsync();

        await Assert.ThrowsAsync<BoardUnreachableException>(() => setup.SessionAsync());
    }

    [Fact(DisplayName = "INV-094: A board that is silent is reported with what the owner can check")]
    public async Task A_silent_board_is_reported_with_what_to_check()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();

        var fault = await Assert.ThrowsAsync<BoardUnreachableException>(() => BoardSession.OpenAsync("127.0.0.1", ((IPEndPoint)silent.LocalEndpoint).Port, default));

        Assert.Matches("^Nothing came from the board for [0-9]+ seconds. Check its power, and its cable or WiFi.$", fault.Message);
    }
}
