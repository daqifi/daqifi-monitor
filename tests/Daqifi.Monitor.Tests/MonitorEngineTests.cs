using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;

namespace Daqifi.Monitor.Tests;

public sealed class MonitorEngineTests
{
    private const string StillStreams = "The board is back and still streams this recording. " +
        "When its file is here, the check shows if the card took everything.";

    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    [Fact(DisplayName = "INV-017, INV-019, INV-021: Each hour the file comes here and the recording goes on")]
    public async Task Each_hour_the_file_comes_here_and_the_recording_goes_on()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        await setup.PassAsync(TimeSpan.FromMinutes(59));
        Assert.Empty(setup.Library.List());

        await setup.PassAsync(_minute);
        await setup.PassAsync(_hour);

        Assert.True(setup.Board.Streaming);
        var recordings = setup.Library.List();
        Assert.Equal(["log_20261231_060000.bin", "log_20261231_050000.bin"], recordings.Select(r => r.Name));
        Assert.All(recordings, r => Assert.Equal("Greenhouse", r.Label));
        Assert.Equal(setup.Board.Files["DAQiFi/log_20261231_050000.bin"], await File.ReadAllBytesAsync(setup.Library.PathOf("log_20261231_050000.bin")));
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 15, 0, 0, TimeSpan.Zero), setup.Engine.View().NextCollectionAt);
    }

    /// <summary>As on a Raspberry Pi without internet: after a power cut its clock can go on weeks in the past.</summary>
    [Theory(DisplayName = "INV-019: A clock that goes back does not stop the hourly copies")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clock_that_goes_back_does_not_stop_the_hourly_copies(bool withoutCard)
    {
        await using var setup = new TestSetup(isUsb: withoutCard);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);
        await setup.PassMinutesAsync(30);

        setup.Time.Off = TimeSpan.FromDays(-20);
        await setup.PassMinutesAsync(1);
        Assert.Single(setup.Library.List());
        var next = Assert.NotNull(setup.Engine.View().NextCollectionAt);
        Assert.InRange(next - setup.Time.GetUtcNow(), TimeSpan.FromMinutes(55), _hour);

        await setup.PassMinutesAsync(125);
        Assert.Equal(3, setup.Library.List().Count);
        Assert.True(setup.Board.Streaming);
    }

    /// <summary>A time server moves the clock by a moment each day.</summary>
    [Fact(DisplayName = "INV-019: A clock that is set back by seconds right after a start begins no new file")]
    public async Task A_clock_that_is_set_back_by_seconds_begins_no_new_file()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        setup.Time.Off = TimeSpan.FromSeconds(-40);
        await setup.PassAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(setup.Library.List());
    }

    [Fact(DisplayName = "INV-017, INV-031: Stop brings the last file here")]
    public async Task Stop_brings_the_last_file_here()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        await setup.PassAsync(_minute);
        await setup.PassAsync(TimeSpan.FromHours(3));
        Assert.Empty(setup.Library.List());

        await setup.StopAsync();

        Assert.Single(setup.Library.List());
        Assert.False(setup.Board.Streaming);
        await setup.PassAsync(_hour);
        Assert.False(setup.Board.Streaming);
        Assert.Null(setup.Engine.View().Plan);
    }

    [Fact(DisplayName = "INV-033, INV-034: A board that stopped by itself records again and its file is kept")]
    public async Task A_board_that_stopped_by_itself_records_again_and_its_file_is_kept()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Time.Pass(TimeSpan.FromMinutes(20));
        setup.Board.EndRecording();

        await setup.PassAsync(_minute);

        Assert.True(setup.Board.Streaming);
        Assert.NotEqual(HealthState.Complete, Assert.Single(setup.Library.List()).Health!.State);
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text == "The board had stopped the recording by itself. The monitor starts it again.");
    }

    [Fact(DisplayName = "INV-007, INV-009, INV-035: The recording goes on while the board can not be reached and is collected later")]
    public async Task The_recording_goes_on_while_the_board_can_not_be_reached_and_is_collected_later()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(_minute);
        await setup.Board.GoOfflineAsync();
        for (var i = 0; i < 5; i++)
        {
            await setup.PassAsync(_hour);
        }

        Assert.False(setup.Engine.View().Online);
        Assert.Single(setup.Engine.View().Events, e => e.IsProblem);
        setup.Board.ComeBack();
        await setup.PassAsync(_minute);

        Assert.True(setup.Engine.View().Online);
        Assert.True(setup.Board.Streaming);
        Assert.Equal(StillStreams, Assert.Single(setup.Engine.View().Events, e => e.Text.StartsWith("The board is back")).Text);
        var recording = Assert.Single(setup.Library.List());
        Assert.Equal(((5 * 3600) + 120) * 10, (await setup.Library.GetPreviewAsync(recording, default)).Rows);
    }

    [Fact(DisplayName = "INV-035: A stream that went on while the card took nothing is not called a recording without a break")]
    public async Task A_stream_that_went_on_is_no_proof_for_the_card()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        await setup.PassAsync(_minute);
        setup.Board.CountsLoss = false;
        setup.Board.StallCard();
        await setup.Board.GoOfflineAsync();
        for (var i = 0; i < 5; i++)
        {
            await setup.PassAsync(_hour);
        }

        setup.Board.ComeBack();
        await setup.PassAsync(_minute);

        Assert.Equal(StillStreams, Assert.Single(setup.Engine.View().Events, e => e.Text.StartsWith("The board is back")).Text);
        await setup.StopAsync();
        Assert.Equal(HealthState.Gaps, Assert.Single(setup.Library.List()).Health!.State);
    }

    [Theory(DisplayName = "INV-016: Settings that a loss of power damaged are kept, and the owner is told")]
    [InlineData(0)]
    [InlineData(500)]
    public async Task Damaged_settings_are_kept_and_the_owner_is_told(int zeros)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Engine.Dispose();
        await File.WriteAllBytesAsync(setup.StatePath, new byte[zeros]);

        setup.Restart();
        await setup.Engine.TickAsync(default);

        Assert.Contains("can't be read", Assert.Single(setup.Engine.View().Events, e => e.IsProblem).Text);
        Assert.Equal(zeros, new FileInfo(setup.StatePath + ".unreadable").Length);

        // Said once, and it stays in the list.
        setup.Restart();
        Assert.Single(setup.Engine.View().Events);
    }

    [Fact(DisplayName = "INV-016: A restart of the computer does not lose the recording")]
    public async Task A_restart_of_the_computer_does_not_lose_the_recording()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Restart();

        await setup.PassAsync(_hour);

        Assert.Equal("log_20261231_050000.bin", Assert.Single(setup.Library.List()).Name);
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-150: With a full disk, a recording on the card goes on, and its file comes when there is room")]
    public async Task With_a_full_disk_a_recording_on_the_card_goes_on()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.FreeSpace = 5_000_000;
        for (var i = 0; i < 6; i++)
        {
            await setup.PassAsync(_hour / 2);
            Assert.True(setup.Board.Streaming);
        }

        Assert.Empty(setup.Library.List());
        Assert.Empty(setup.Board.Files.Keys);
        Assert.Contains("disk of the computer is full", Assert.Single(setup.Engine.View().Events, e => e.IsProblem).Text);
        Assert.Contains("is full", (await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.CollectNowAsync(default))).Message);
        Assert.True(setup.Board.Streaming);

        setup.FreeSpace = 1_000_000_000;
        await setup.PassAsync(_minute);

        Assert.Single(setup.Library.List());
        Assert.Null(setup.Engine.View().RoomTrouble);
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-150: With a disk that takes no file, a recording on the card goes on, and its file comes later")]
    public async Task With_a_disk_that_takes_no_file_a_recording_on_the_card_goes_on()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        // A folder in the place of the new file: nothing can be written there, whoever runs the test.
        Directory.CreateDirectory(setup.StatePath + ".new");
        for (var i = 0; i < 6; i++)
        {
            await setup.PassAsync(_hour / 2);
            Assert.True(setup.Board.Streaming);
        }

        Assert.Empty(setup.Library.List());
        Assert.Contains("takes no file", setup.Engine.View().RoomTrouble);
        Assert.Single(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("takes no file"));
        Assert.Contains("takes no file", (await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.CollectNowAsync(default))).Message);
        Assert.True(setup.Board.Streaming);

        Directory.Delete(setup.StatePath + ".new");
        await setup.PassAsync(_minute);

        Assert.Single(setup.Library.List());
        Assert.Null(setup.Engine.View().RoomTrouble);
        Assert.True(setup.Board.Streaming);
        Assert.Contains(setup.Engine.View().Events, e => e.Text.Contains("takes files again"));
    }

    [Fact(DisplayName = "INV-150, INV-151: The warning about a disk that takes no file ends with its trouble, also when no file is due")]
    public async Task The_warning_about_a_disk_that_takes_no_file_ends_with_its_trouble()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        Directory.CreateDirectory(setup.StatePath + ".new");
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.CollectNowAsync(default));
        await setup.PassMinutesAsync(2);
        Assert.Contains("takes no file", setup.Engine.View().RoomTrouble);

        Directory.Delete(setup.StatePath + ".new");
        await setup.PassMinutesAsync(1);

        Assert.Null(setup.Engine.View().RoomTrouble);
        Assert.Single(setup.Engine.View().Events, e => e.Text.Contains("takes files again"));
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-150: When a file can't be saved here, the next recording starts at once")]
    public async Task When_a_file_can_not_be_saved_here_the_next_recording_starts_at_once()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        var name = setup.Engine.View().Current!.Name;
        var inTheWay = setup.Library.PathOf(name) + ".part";
        Directory.CreateDirectory(inTheWay);

        await setup.PassAsync(_hour);

        Assert.True(setup.Board.Streaming);
        Assert.Empty(setup.Library.List());
        var said = Assert.Single(setup.Engine.View().Events, e => e.IsProblem && e.Text.StartsWith($"{name} can't be saved here", StringComparison.Ordinal)).Text;
        Assert.DoesNotContain(setup.Library.Folder, said);
        Assert.Contains(setup.Log.Lines, l => l.Contains(inTheWay, StringComparison.Ordinal));
        Directory.Delete(inTheWay);
        await setup.PassAsync(_hour);
        Assert.Equal(2, setup.Library.List().Count);
    }

    [Theory(DisplayName = "INV-022, INV-150: The check of a recording waits while its result can't be kept, the log says so once, and the others are checked")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_check_waits_while_its_result_can_not_be_kept(int blocked)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(_hour);
        await setup.PassAsync(_hour);
        var names = setup.Library.List().OrderByDescending(r => r.SamplesFrom).Select(r => r.Name).ToList();
        Assert.Equal(2, names.Count);
        names.ForEach(setup.Library.ForgetHealth);
        var inTheWay = names.Take(blocked).Select(n => setup.Library.PathOf(n) + ".info.json.new").ToList();
        inTheWay.ForEach(f => Directory.CreateDirectory(f));

        await setup.PassMinutesAsync(3);
        Assert.Equal(names.Skip(blocked), setup.Library.List().Where(r => r.Health?.State == HealthState.Complete).Select(r => r.Name));
        Assert.Equal(names.Take(blocked), names.Where(n => setup.Log.Lines.Count(l => l.Contains($"The check of {n}", StringComparison.Ordinal)) == 1));
        Assert.True(setup.Board.Streaming);

        inTheWay.ForEach(Directory.Delete);
        await setup.PassMinutesAsync(1);
        Assert.All(setup.Library.List(), r => Assert.Equal(HealthState.Complete, r.Health!.State));
    }

    [Fact(DisplayName = "INV-020, INV-022: A download that breaks off leaves no file and is tried again")]
    public async Task A_download_that_breaks_off_leaves_no_file_and_is_tried_again()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Board.CutDownloads.Enqueue(5000);

        await setup.PassAsync(_hour);
        Assert.Empty(setup.Library.List());
        Assert.Empty(Directory.GetFiles(setup.Library.Folder));

        await setup.PassAsync(_minute);
        Assert.Single(setup.Library.List());
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-022: Downloads that always break off do not keep the board from recording")]
    public async Task Downloads_that_always_break_off_do_not_keep_the_board_from_recording()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        for (var i = 0; i < 3; i++)
        {
            setup.Board.CutDownloads.Enqueue(5000);
        }

        await setup.PassAsync(_hour);
        await setup.PassAsync(_minute);
        await setup.PassAsync(_minute);
        Assert.False(setup.Board.Streaming);
        await setup.PassAsync(_minute);
        Assert.True(setup.Board.Streaming);
        Assert.Empty(setup.Library.List());

        // The next one gets through, and the one after that brings the first.
        await setup.PassAsync(_hour);
        await setup.PassAsync(_hour);
        Assert.Equal(3, setup.Library.List().Count);
    }

    [Fact(DisplayName = "INV-023: A file that the card can not read does not hold up the others")]
    public async Task A_file_that_the_card_can_not_read_does_not_hold_up_the_others()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Board.FailedDownloads.Enqueue("read");

        await setup.PassAsync(_hour);

        Assert.True(setup.Board.Streaming);
        Assert.Empty(setup.Library.List());
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("FAILED read"));
        await setup.PassAsync(_hour);
        Assert.Equal(2, setup.Library.List().Count);
    }

    [Fact(DisplayName = "INV-022: A file that always ends the connection does not stop the recording after each hour")]
    public async Task A_file_that_always_ends_the_connection_does_not_stop_the_recording_after_each_hour()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Board.BrokenFile = setup.Engine.View().Current!.Name;

        var looksWithoutRecording = 0;
        for (var passed = TimeSpan.Zero; passed < 48 * _hour;)
        {
            var step = setup.Board.Streaming ? _hour / 2 : _minute;
            await setup.PassAsync(step);
            passed += step;
            looksWithoutRecording += setup.Board.Streaming ? 0 : 1;
        }

        // Three at first, and then after 1, 2, 4, and every 8 hours.
        Assert.InRange(looksWithoutRecording, 9, 11);
        Assert.InRange(setup.Library.List().Count, 44, 48);

        setup.Board.BrokenFile = null;
        await setup.Engine.CollectNowAsync(default);
        Assert.Contains(setup.Library.List(), r => r.Name == "log_20261231_050000.bin");
    }

    [Fact(DisplayName = "INV-023: A recording that the card refuses does not hold up the next one")]
    public async Task A_recording_that_the_card_refuses_does_not_hold_up_the_next_one()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Board.UnreadableFile = setup.Engine.View().Current!.Name;

        await setup.PassAsync(_hour);
        Assert.Empty(setup.Library.List());
        await setup.PassAsync(_hour);

        Assert.NotEqual(setup.Board.UnreadableFile, Assert.Single(setup.Library.List()).Name);
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-023, INV-025: Without the note of the board, a file that can't be read does not hide the one after it")]
    public async Task Without_the_note_an_unreadable_file_does_not_hide_the_one_after_it()
    {
        await using var setup = new TestSetup(splitsAt: 200_000);
        setup.Board.WritesNoNote = true;
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        await setup.PassMinutesAsync(60);
        setup.Board.UnreadableFile = "-1.bin";

        await setup.StopAsync();

        Assert.Equal(
            ["log_20261231_050000-2.bin", "log_20261231_050000.bin"],
            setup.Library.List().Select(r => r.Name).Order(StringComparer.Ordinal));
    }

    [Fact(DisplayName = "INV-101: Files on the card of the earlier board wait until the owner chooses that board again")]
    public async Task Files_on_the_card_of_the_earlier_board_wait_for_it()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(_minute);
        await setup.Engine.StopAsync(default);
        await using var other = new SimulatedBoard(setup.Time) { SerialNumber = 99 };

        await setup.Engine.ConnectAsync("127.0.0.1", other.Port, default);
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem == false && e.Text.StartsWith("One recording is still on the card of the earlier board."));
        await setup.PassAsync(_hour);
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(_hour);
        await setup.StopAsync();

        Assert.DoesNotContain(other.Commands, c => c.Contains("log_20261231_050000", StringComparison.Ordinal));
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text.Contains("not on the card"));
        Assert.DoesNotContain(setup.Library.List(), r => r.Name == "log_20261231_050000.bin");

        setup.Restart();
        await setup.ConnectAsync();
        await setup.PassAsync(_minute);
        Assert.Contains(setup.Library.List(), r => r is { Name: "log_20261231_050000.bin", Health.State: HealthState.Complete });
    }

    [Fact(DisplayName = "INV-024, INV-101: The last file is found in its folder after a change of boards")]
    public async Task The_last_file_is_found_in_its_folder_after_a_change_of_boards()
    {
        await using var setup = new TestSetup(splitsAt: 200_000);
        setup.Board.WritesNoNote = true;
        setup.Board.Folder = 3;
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        await setup.PassMinutesAsync(60);
        setup.Board.EndRecording();
        setup.Board.MoveFile("P003/log_20261231_050000-2.bin", "P004/log_20261231_050000-2.bin");
        setup.Board.UnreadableFile = "log_20261231_050000-2.bin";
        await setup.StopAsync();
        Assert.Equal(2, setup.Library.List().Count);

        await using var other = new SimulatedBoard(setup.Time) { SerialNumber = 99 };
        await setup.Engine.ConnectAsync("127.0.0.1", other.Port, default);
        setup.Board.UnreadableFile = null;
        setup.Restart();
        await setup.ConnectAsync();
        await setup.PassMinutesAsync(1);

        Assert.Equal(3, setup.Library.List().Count);
    }

    [Fact(DisplayName = "INV-003, INV-099: Without a saved serial number, the board that answers at the address becomes ours")]
    public async Task Without_a_saved_serial_number_the_board_at_the_address_becomes_ours()
    {
        await using var setup = new TestSetup();
        File.WriteAllText(setup.StatePath, $$"""{ "host": "127.0.0.1", "port": {{setup.Board.Port}} }""");
        setup.Restart();

        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        await setup.PassMinutesAsync(3);
        Assert.False(setup.Engine.View().Current!.IsInDoubt);
        await setup.StopAsync();

        Assert.Equal(HealthState.Complete, Assert.Single(setup.Library.List()).Health!.State);
        Assert.Contains("\"1234\"", File.ReadAllText(setup.StatePath));
    }

    [Theory(DisplayName = "INV-103: A disk that fails for a moment costs neither the connection nor the serial number")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disk_that_fails_for_a_moment_costs_neither_the_connection_nor_the_serial_number(bool isUsb)
    {
        await using var setup = new TestSetup(isUsb: isUsb);
        File.WriteAllText(setup.StatePath, $$"""{ "host": "{{(isUsb ? setup.UsbPort : "127.0.0.1")}}", "port": {{setup.Board.Port}} }""");
        setup.Restart();

        // A folder in the place of the new file: nothing can be written there, whoever runs the test.
        Directory.CreateDirectory(setup.StatePath + ".new");
        await setup.PassAsync(_minute);
        await (await setup.SessionAsync()).DisposeAsync();
        Assert.DoesNotContain("\"1234\"", File.ReadAllText(setup.StatePath));

        Directory.Delete(setup.StatePath + ".new");
        await setup.PassAsync(_minute);
        Assert.Contains("\"1234\"", File.ReadAllText(setup.StatePath));
    }

    [Theory(DisplayName = "INV-154: A stop reaches the board also when the disk of the computer fails")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_reaches_the_board_also_when_the_disk_fails(bool withoutCard)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { WithoutCard = withoutCard }, default);
        Directory.CreateDirectory(setup.StatePath + ".new");

        var error = await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));

        Assert.False(setup.Board.Streaming);
        Assert.Contains("has stopped, but the monitor can't save that", error.Message);
        Directory.Delete(setup.StatePath + ".new");
        await setup.PassAsync(_hour);
        Assert.False(setup.Board.Streaming);
        Assert.Null(setup.Engine.View().Plan);
        Assert.Single(setup.Library.List());
    }

    [Theory(DisplayName = "INV-154, INV-075: A recording that came straight here is complete after the disk failed at its stop")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_recording_is_complete_after_the_disk_failed_at_its_stop(bool settingsFailToo, bool restarts)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { WithoutCard = true }, default);
        var name = setup.Engine.View().Current!.Name;
        List<string> inTheWay = [setup.Library.PathOf(name) + ".info.json.new"];
        if (settingsFailToo)
        {
            inTheWay.Add(setup.StatePath + ".new");
        }

        inTheWay.ForEach(path => Directory.CreateDirectory(path));
        var error = await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        await setup.PassAsync(_minute);

        Assert.False(setup.Board.Streaming);
        Assert.Contains(settingsFailToo ? "starts the recording again" : "can't finish its file", error.Message);
        Assert.Empty(setup.Library.List());

        inTheWay.ForEach(Directory.Delete);
        if (restarts && !settingsFailToo)
        {
            setup.Restart();
        }

        await setup.PassAsync(_minute);
        if (restarts)
        {
            setup.Restart();
        }

        var recording = Assert.Single(setup.Library.List());
        Assert.Equal(name, recording.Name);
        Assert.Equal(new FileInfo(setup.Library.PathOf(name)).Length, recording.Size);
        Assert.DoesNotContain("can't be read", (await setup.Library.CheckAsync(name, isWhole: true, default)).Text ?? "");
        Assert.False(setup.Board.Streaming);
    }

    /// <summary>A recording straight to the computer whose disk has been full for some seconds. The board streams on to nobody.</summary>
    private static async Task<(TestSetup Setup, string Name, Action MakeRoom)> FillDiskAsync(bool isUsb = true)
    {
        var setup = new TestSetup(isUsb: isUsb);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { WithoutCard = true }, default);
        await setup.PassMinutesAsync(1);
        var name = setup.Engine.View().Current!.Name;
        List<string> inTheWay = [setup.Library.PathOf(name) + ".info.json.new", setup.StatePath + ".new"];
        inTheWay.ForEach(path => Directory.CreateDirectory(path));
        setup.IsDiskFull = true;
        setup.Time.Pass(TimeSpan.FromSeconds(8));
        await TestSetup.Eventually(() => setup.Engine.LiveHasEnded);
        Assert.True(setup.Board.Streaming);
        return (setup, name, () =>
        {
            setup.IsDiskFull = false;
            inTheWay.ForEach(Directory.Delete);
        });
    }

    [Theory(DisplayName = "INV-032, INV-154: A stop some seconds after the disk got full reaches the board, and the file comes when there is room")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_after_the_disk_got_full_reaches_the_board(bool isUsb)
    {
        var (setup, name, makeRoom) = await FillDiskAsync(isUsb);
        await using var _ = setup;

        var error = await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));

        Assert.False(setup.Board.Streaming);
        Assert.Contains("has stopped, but the monitor can't save that", error.Message);
        Assert.Single(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        Assert.Null(setup.Engine.View().Activity);
        await setup.PassAsync(_minute);
        Assert.Empty(setup.Library.List());
        Assert.DoesNotContain(".live", setup.Engine.View().Problem);

        makeRoom();
        await setup.PassAsync(_minute);
        var recording = Assert.Single(setup.Library.List());
        Assert.Equal(name, recording.Name);
        Assert.InRange((await setup.Library.GetPreviewAsync(recording, default)).Rows, 600, 700);
        Assert.Equal(HealthState.Gaps, recording.Health!.State);
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("could not save all samples", StringComparison.Ordinal));
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text.Contains(".live", StringComparison.Ordinal));
        Assert.False(setup.Board.Streaming);
    }

    [Theory(DisplayName = "INV-032, INV-154: When the disk is full and the stop does not reach the board, the page says so, and says when it stopped")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_that_does_not_reach_the_board_is_not_called_one(bool hasRoomFirst)
    {
        var (setup, _, makeRoom) = await FillDiskAsync();
        await using var _ = setup;
        setup.Opening = () => throw new BoardUnreachableException("No cable.");

        var error = await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));

        Assert.Contains("did not reach the board", error.Message);
        Assert.True(setup.Board.Streaming);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text == "Recording stopped.");

        if (hasRoomFirst)
        {
            makeRoom();
            await setup.PassAsync(_minute);
            Assert.True(setup.Board.Streaming);
            Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        }

        setup.Opening = () => { };
        await setup.PassAsync(_minute);
        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        if (!hasRoomFirst)
        {
            makeRoom();
        }

        await setup.PassAsync(_minute);
        Assert.Single(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        Assert.Single(setup.Library.List());
    }

    [Fact(DisplayName = "INV-154: While the disk is full the board does not stream to nobody, and the recording goes on when there is room")]
    public async Task A_recording_goes_on_when_the_disk_has_room()
    {
        var (setup, name, makeRoom) = await FillDiskAsync();
        await using var _ = setup;

        await setup.PassAsync(_minute);
        Assert.False(setup.Board.Streaming);

        makeRoom();
        await setup.PassAsync(_minute);
        Assert.Equal(name, Assert.Single(setup.Library.List()).Name);
        Assert.True(setup.Board.Streaming);
        Assert.NotEqual(name, setup.Engine.View().Current!.Name);
    }

    [Theory(DisplayName = "INV-032: Another board does not confirm the stop of the earlier one, and the owner hears that that one can still record")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_board_does_not_confirm_a_stop(bool withoutCard)
    {
        TestSetup setup;
        var makeRoom = () => { };
        if (withoutCard)
        {
            (setup, _, makeRoom) = await FillDiskAsync();
        }
        else
        {
            setup = new TestSetup();
            await setup.ConnectAsync();
            await setup.Engine.StartAsync(TestSetup.Plan(), default);
            await setup.PassAsync(_minute);
        }

        await using var running = setup;
        setup.Opening = () => throw new BoardUnreachableException("The board is out of reach.");
        await Assert.ThrowsAnyAsync<Exception>(() => setup.Engine.StopAsync(default));
        makeRoom();
        await setup.PassAsync(_minute);

        setup.Opening = () => { };
        await using var other = new SimulatedBoard(setup.Time) { SerialNumber = 99 };
        await setup.Engine.ConnectAsync("127.0.0.1", other.Port, default);
        await setup.PassAsync(_minute);
        await setup.PassAsync(_minute);

        Assert.True(setup.Board.Streaming);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        Assert.Single(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("did not reach the earlier board, so that one can still record", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-099, INV-100, INV-154: With a full disk, a stream in doubt ends only when the owner says so")]
    public async Task With_a_full_disk_a_stream_in_doubt_ends_only_for_the_owner()
    {
        var (setup, _, _) = await FillDiskAsync();
        await using var _ = setup;
        setup.Board.StreamTo(0);

        Assert.Contains("nothing proves", (await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default))).Message);
        Assert.True(setup.Board.Streaming);

        Assert.Contains("has stopped", (await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default, isCertain: true))).Message);
        Assert.False(setup.Board.Streaming);
    }

    [Theory(DisplayName = "INV-154, INV-075: A start or another choice of the board right after such a stop finishes the recording first")]
    [InlineData("live")]
    [InlineData("card")]
    [InlineData("board")]
    public async Task What_comes_right_after_such_a_stop_finishes_the_recording_first(string next)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { WithoutCard = true }, default);
        var name = setup.Engine.View().Current!.Name;
        var inTheWay = setup.Library.PathOf(name) + ".info.json.new";
        Directory.CreateDirectory(inTheWay);
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        Task GoOnAsync() => next == "board"
            ? setup.ConnectAsync()
            : setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { WithoutCard = next == "live" }, default);

        // The disk still fails.
        Assert.Contains("can't finish its file", (await Assert.ThrowsAsync<MonitorException>(GoOnAsync)).Message);
        Assert.False(setup.Board.Streaming);

        Directory.Delete(inTheWay);
        await GoOnAsync();

        var recording = Assert.Single(setup.Library.List());
        Assert.Equal(name, recording.Name);
        Assert.Equal(new FileInfo(setup.Library.PathOf(name)).Length, recording.Size);
        Assert.Equal(next != "board", setup.Board.Streaming);
    }

    [Theory(DisplayName = "INV-154: A start that the disk refuses leaves nothing behind")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_start_that_the_disk_refuses_leaves_nothing_behind(bool withoutCard)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        Directory.CreateDirectory(setup.StatePath + ".new");

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default));

        Assert.Null(setup.Engine.View().Current);
        Directory.Delete(setup.StatePath + ".new");
        await setup.PassAsync(2 * _minute);
        var view = setup.Engine.View();
        Assert.Null(view.Current);
        Assert.Null(view.Plan);
        Assert.DoesNotContain("log_", File.ReadAllText(setup.StatePath));
        Assert.DoesNotContain(view.Events, e => e.IsProblem);
        Assert.False(setup.Board.Streaming);
    }

    [Theory(DisplayName = "INV-103: A disk that fails at the start of a recording without the card leaves the connection free")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disk_that_fails_at_a_start_without_the_card_leaves_the_connection_free(bool isUsb)
    {
        await using var setup = new TestSetup(isUsb: isUsb);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { WithoutCard = true }, default);
        await setup.PassMinutesAsync(1);
        await setup.CutConnectionAsync();
        var opened = 0;
        setup.Opening = () =>
        {
            // The look comes first, and the recording opens the second connection.
            if (++opened == 2)
            {
                Directory.CreateDirectory(setup.StatePath + ".new");
            }
        };
        await TestSetup.Eventually(() =>
        {
            setup.Engine.TickAsync(default).ContinueWith(_ => { }).Wait();
            return opened >= 2;
        });

        await (await setup.SessionAsync()).DisposeAsync();
        Directory.Delete(setup.StatePath + ".new");
        await setup.PassMinutesAsync(1);
        Assert.NotNull(setup.Engine.View().LiveRows);
    }

    [Fact(DisplayName = "INV-005: A stream of another program is left alone")]
    public async Task A_stream_of_another_program_is_left_alone()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Board.EndRecording();
        setup.Board.StreamTo(0);

        await setup.PassAsync(_hour);

        Assert.True(setup.Board.Streaming);
        Assert.Equal(0, setup.Board.Interface);
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        Assert.DoesNotContain("SYST:STR:STOP", setup.Board.Commands);
    }

    [Fact(DisplayName = "INV-015: A start that the board refuses leaves no plan")]
    public async Task A_start_that_the_board_refuses_leaves_no_plan()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Board.RefusesStart = true;

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StartAsync(TestSetup.Plan(), default));

        Assert.Null(setup.Engine.View().Plan);
        Assert.Null(setup.Engine.View().Current);
        Assert.Null(setup.Engine.View().CardTrouble);
    }

    [Fact(DisplayName = "INV-032: A stop holds also when the board can not be reached")]
    public async Task A_stop_holds_also_when_the_board_can_not_be_reached()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.Board.GoOfflineAsync();
        setup.Time.Pass(_hour);

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.StartsWith("The stop did not reach the board"));
        setup.Board.ComeBack();
        await setup.PassAsync(_minute);

        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Library.List());
        Assert.Single(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
    }

    [Theory(DisplayName = "INV-094, INV-098: A board that refuses to tell its state is recorded, collected and stopped like any other")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_board_that_refuses_to_tell_its_state_is_stopped_like_any_other(bool computerRestarts)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Board.RefusesState = true;
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        await setup.PassAsync(_minute);
        Assert.True(setup.Engine.View().Online);
        Assert.True(setup.Engine.View().Board!.Recording);
        await setup.PassAsync(_hour);
        Assert.Single(setup.Library.List());
        Assert.True(setup.Board.Streaming);

        if (computerRestarts)
        {
            setup.Restart();
        }

        setup.Time.Pass(_minute);
        await setup.Engine.StopAsync(default);
        Assert.False(setup.Board.Streaming);
        Assert.Contains(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        Assert.False(setup.Engine.View().Board!.IsOld);

        await setup.Engine.TickAsync(default);
        Assert.Equal(2, setup.Library.List().Count);
        Assert.All(setup.Library.List(), r => Assert.Equal(HealthState.Complete, r.Health!.State));
        Assert.All(setup.Library.List(), r => Assert.Equal(16, r.Scaling!.AnalogPorts));
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.IsProblem);
    }

    [Fact(DisplayName = "INV-032, INV-094, INV-098: A stop reaches a board that refuses to tell if it streams, but says that it is to the card")]
    public async Task A_stop_reaches_a_board_that_refuses_to_tell_if_it_streams()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        (setup.Board.RefusesState, setup.Board.RefusesAllState) = (true, true);

        await setup.PassAsync(_minute);
        Assert.True(setup.Board.Streaming);
        await setup.Engine.StopAsync(default);

        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        (setup.Board.RefusesState, setup.Board.RefusesAllState) = (false, false);
        await setup.PassAsync(_minute);
        Assert.Single(setup.Library.List());
    }

    [Theory(DisplayName = "INV-094: The rest of a stream in front of an answer is no error, and nobody has to read it")]
    [InlineData(new byte[] { 0xBB, 0xD9, 0xDC, 0xD4, (byte)'*' })]
    [InlineData(new byte[] { 0xBB, (byte)'\n', 0xD9, (byte)'7', (byte)'\n', (byte)'5' })]
    public async Task The_rest_of_a_stream_in_front_of_an_answer_is_no_error(byte[] rest)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Board.RefusesState = true;

        setup.Board.StreamRest = rest;
        await setup.PassAsync(_minute);
        Assert.True(setup.Engine.View().Online);
        Assert.Null(setup.Engine.View().Problem);
        setup.Board.StreamRest = rest;
        await setup.Engine.StopAsync(default);

        Assert.False(setup.Board.Streaming);
        Assert.Empty(setup.Board.StreamRest);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.IsProblem);
    }

    [Theory(DisplayName = "INV-005: A stream over USB that never went to the card is not the monitor's recording without its card")]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(40, true)]
    public async Task A_stream_over_USB_that_never_went_to_the_card_is_not_the_recording(int secondsLater, bool collects)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Time.Pass(TimeSpan.FromSeconds(secondsLater));
        setup.Board.EndRecording();
        setup.Board.StreamTo(0, withCard: false);

        if (collects)
        {
            await setup.PassAsync(_hour);
            await setup.PassAsync(_minute);
        }
        else
        {
            var problem = await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
            Assert.StartsWith("The board streams, and nothing proves", problem.Message);
            await setup.PassAsync(_minute);
        }

        Assert.True(setup.Board.Streaming);
        Assert.Equal(0, setup.Board.Interface);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
    }

    [Theory(DisplayName = "INV-005, INV-098: A recording that the monitor has saved is no proof that the stream is its own")]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    [InlineData(40, false, true)]
    [InlineData(1200, false, false)]
    [InlineData(1200, false, true)]
    public async Task A_saved_recording_is_no_proof_that_the_stream_is_its_own(int secondsLater, bool refusesToSayIfItStreams, bool collects)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Time.Pass(TimeSpan.FromSeconds(secondsLater));
        setup.Board.EndRecording();
        setup.Board.StreamTo(0);
        (setup.Board.RefusesState, setup.Board.RefusesInterface, setup.Board.RefusesAllState) = (true, true, refusesToSayIfItStreams);

        if (collects)
        {
            await setup.PassAsync(_hour);
        }
        else
        {
            await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
            Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.StartsWith("The stop did not reach the board"));
            await setup.PassAsync(_minute);
        }

        Assert.True(setup.Board.Streaming);
        Assert.Equal(0, setup.Board.Interface);
        Assert.Equal("The board refused to tell where its stream goes: it can be the stream of another program", setup.Engine.View().Problem);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
    }

    [Fact(DisplayName = "INV-032, INV-098: While the board does not tell where its stream goes, a stop stays open")]
    public async Task While_the_board_does_not_tell_where_its_stream_goes_a_stop_stays_open()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        (setup.Board.RefusesState, setup.Board.RefusesInterface) = (true, true);

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        Assert.True(setup.Board.Streaming);

        setup.Board.RefusesInterface = false;
        await setup.PassAsync(_minute);
        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
    }

    [Theory(DisplayName = "INV-005, INV-098: The stream of another program goes on when the board refuses to tell its state")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_stream_of_another_program_goes_on_when_the_board_refuses_to_tell_its_state(bool refusesInterface)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        (setup.Board.RefusesState, setup.Board.RefusesInterface) = (true, refusesInterface);
        setup.Board.StreamTo(0);

        await setup.PassAsync(_minute);
        var problem = await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));

        Assert.StartsWith("Another program streams", problem.Message);
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-091: While the USB port is there, a silent board starts no search of the other ports before the third look")]
    public async Task A_silent_board_on_its_USB_port_starts_no_search_at_once()
    {
        await using var setup = new TestSetup(isUsb: true);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.Board.GoOfflineAsync();

        await setup.PassAsync(_minute);
        await setup.PassAsync(_minute);
        Assert.Equal(0, setup.Finder.Searches);
        await setup.PassAsync(_minute);
        Assert.Equal(1, setup.Finder.Searches);
    }

    [Fact(DisplayName = "INV-003, INV-036, INV-037: A board with a new address is found by its serial number")]
    public async Task A_board_with_a_new_address_is_found_by_its_serial_number()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.Board.GoOfflineAsync();
        await using var other = new SimulatedBoard(setup.Time) { SerialNumber = 99 };
        await using var moved = new SimulatedBoard(setup.Time);
        setup.Finder.Boards.Add(new FoundBoard("Other", "99", "127.0.0.2", other.Port));
        setup.Finder.Boards.Add(new FoundBoard("Mine", "1234", "localhost", moved.Port));

        for (var i = 0; i < 3; i++)
        {
            await setup.PassAsync(_minute);
        }

        Assert.Equal("localhost", setup.Engine.View().Host);
        Assert.True(moved.Streaming);
        Assert.False(other.Streaming);
    }

    [Fact(DisplayName = "INV-036, INV-037, INV-091: A board in another USB socket is found at the next look")]
    public async Task A_board_in_another_USB_socket_is_found_at_the_next_look()
    {
        await using var setup = new TestSetup(isUsb: true);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(_minute);
        setup.Board.LosePower();
        setup.UsbPort = "/dev/ttyMOVED";
        setup.Finder.Boards.Add(new FoundBoard("USB cable", "99", "/dev/ttyOTHER", 0));

        // Not found yet, as with a board that is still starting.
        await setup.PassAsync(_minute);
        Assert.Equal(1, setup.Finder.Searches);
        Assert.Equal("/dev/ttyTEST", setup.Engine.View().Host);
        setup.Finder.Boards.Add(new FoundBoard("USB cable", "1234", setup.UsbPort, 0));
        for (var i = 0; i < 5; i++)
        {
            await setup.PassAsync(_minute);
        }

        Assert.Equal("/dev/ttyMOVED", setup.Engine.View().Host);
        Assert.True(setup.Board.Streaming);
        Assert.Contains(setup.Engine.View().Events, e => e.Text.Contains("/dev/ttyMOVED"));
    }

    [Fact(DisplayName = "INV-024: A full folder on the card does not hide a recording")]
    public async Task A_full_folder_on_the_card_does_not_hide_a_recording()
    {
        await using var setup = new TestSetup();
        setup.Board.Folder = 2;
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        await setup.PassAsync(_hour);
        setup.Board.Folder = 3;
        await setup.PassAsync(_hour);

        Assert.Equal(["P003_log_20261231_060000.bin", "P002_log_20261231_050000.bin"], setup.Library.List().Select(r => r.Name));
        Assert.All(setup.Library.List(), r => Assert.NotNull(r.StartedAt));
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-024: The monitor never asks for the list of the card by itself")]
    public async Task The_monitor_never_asks_for_the_list_of_the_card_by_itself()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(_hour);
        await setup.PassAsync(_minute);
        await setup.Engine.CollectNowAsync(default);
        await setup.StopAsync();
        await setup.PassAsync(_hour);

        Assert.DoesNotContain("SYST:STOR:SD:LIS?", setup.Board.Commands);
    }

    [Fact(DisplayName = "INV-024: A recording that is gone from the card is reported once")]
    public async Task A_recording_that_is_gone_from_the_card_is_reported_once()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Board.LosesNextFile = true;

        await setup.PassAsync(_hour);
        await setup.PassAsync(_hour);

        Assert.Single(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("not on the card"));
        Assert.Single(setup.Library.List());
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-042: A file of another program can be copied from the list")]
    public async Task A_file_of_another_program_can_be_copied_from_the_list()
    {
        await using var setup = new TestSetup();
        setup.Board.AddRecording(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero), _minute, [3], 10);
        await setup.ConnectAsync();

        await setup.Engine.ListCardAsync(default);
        await setup.Engine.FetchAsync(Assert.Single(setup.Engine.View().CardFiles!).Path, default);

        Assert.Equal("log_20261230_080000.bin", Assert.Single(setup.Library.List()).Name);
    }

    [Theory(DisplayName = "INV-012: A plan that the board can not do is refused")]
    [InlineData(new int[0], 10, 60)]
    [InlineData(new[] { 16 }, 10, 60)]
    [InlineData(new[] { 1, 1 }, 10, 60)]
    [InlineData(new[] { 1 }, 0, 60)]
    [InlineData(new[] { 1 }, 1001, 60)]
    [InlineData(new[] { 1 }, 10, 4)]
    public void A_plan_that_the_board_can_not_do_is_refused(int[] channels, int rate, int minutes) =>
        Assert.NotNull(new RecordingPlan { Channels = channels, RateHz = rate, CollectEveryMinutes = minutes }.FindFault(16));

    [Fact(DisplayName = "INV-004: Another board is refused while a recording runs")]
    public async Task Another_board_is_refused_while_a_recording_runs()
    {
        await using var setup = new TestSetup();
        await using var other = new SimulatedBoard(setup.Time);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.ConnectAsync("127.0.0.1", other.Port, default));

        Assert.Equal(setup.Board.Port, setup.Engine.View().Port);
        Assert.Empty(other.Commands);
    }

    [Fact(DisplayName = "INV-001: An address without a board does not replace the board that was chosen")]
    public async Task An_address_without_a_board_does_not_replace_the_board_that_was_chosen()
    {
        await using var setup = new TestSetup();
        await using var other = new SimulatedBoard(setup.Time);
        await other.GoOfflineAsync();
        await setup.ConnectAsync();

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.ConnectAsync("127.0.0.1", other.Port, default));
        Assert.Equal(setup.Board.Port, setup.Engine.View().Port);
        await setup.PassAsync(_minute);

        Assert.True(setup.Engine.View().Online);
    }

    [Fact(DisplayName = "INV-006, INV-068: A look during a recording asks only what the board answers then")]
    public async Task A_look_during_a_recording_asks_only_what_the_board_answers_then()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        var before = setup.Board.Commands.Count;

        await setup.PassAsync(_minute);

        Assert.Equal(
            ["*IDN?", "SYST:ECHO -1", "SYST:ERR?", "SYST:STOR:SD:MAXS?", "SYST:STR:INT?", "SYST:STR:START?", "SYST:STR:STATS?", "SYST:SYSInfoPB?", "SYST:StreamData?"],
            setup.Board.Commands.Skip(before).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact(DisplayName = "INV-025: A recording in several files comes in full")]
    public async Task A_recording_in_several_files_comes_in_full()
    {
        await using var setup = new TestSetup(splitsAt: 200_000);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        await setup.PassAsync(_hour);

        Assert.Equal(
            ["log_20261231_050000-1.bin", "log_20261231_050000-2.bin", "log_20261231_050000.bin"],
            setup.Library.List().Select(r => r.Name).Order(StringComparer.Ordinal));
    }

    [Fact(DisplayName = "INV-039, INV-043: The card is neither read nor copied while the board records")]
    public async Task The_card_is_neither_read_nor_copied_while_the_board_records()
    {
        await using var setup = new TestSetup();
        setup.Board.AddFile("DAQiFi/x.bin", [1, 2, 3]);
        await setup.ConnectAsync();
        await setup.Engine.ListCardAsync(default);
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.ListCardAsync(default));
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.FetchAsync("DAQiFi/x.bin", default));

        Assert.True(setup.Board.Streaming);
        Assert.True(setup.Engine.View().Online);
    }
}
