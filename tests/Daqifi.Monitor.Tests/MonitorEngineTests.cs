using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Simulation;

namespace Daqifi.Monitor.Tests;

public sealed class MonitorEngineTests
{
    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    [Fact]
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

    [Fact]
    public async Task Stop_brings_the_last_file_here()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        await setup.PassAsync(TimeSpan.FromHours(3));
        Assert.Empty(setup.Library.List());

        await setup.Engine.StopAsync(default);

        Assert.Single(setup.Library.List());
        Assert.False(setup.Board.Streaming);
        await setup.PassAsync(_hour);
        Assert.False(setup.Board.Streaming);
        Assert.Null(setup.Engine.View().Plan);
    }

    [Fact]
    public async Task A_board_that_stopped_by_itself_records_again_and_its_file_is_kept()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Time.Pass(TimeSpan.FromMinutes(20));
        setup.Board.EndRecording();

        await setup.PassAsync(_minute);

        Assert.True(setup.Board.Streaming);
        Assert.Single(setup.Library.List());
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("by itself"));
    }

    [Fact]
    public async Task The_recording_goes_on_while_the_board_can_not_be_reached_and_is_collected_later()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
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
        var recording = Assert.Single(setup.Library.List());
        Assert.Equal(((5 * 3600) + 60) * 10, (await setup.Library.GetPreviewAsync(recording, default)).Rows);
    }

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task A_start_that_the_board_refuses_leaves_no_plan()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Board.RefusesStart = true;

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StartAsync(TestSetup.Plan(), default));

        Assert.Null(setup.Engine.View().Plan);
        Assert.Null(setup.Engine.View().Current);
    }

    [Fact]
    public async Task A_stop_holds_also_when_the_board_can_not_be_reached()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.Board.GoOfflineAsync();
        setup.Time.Pass(_hour);

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        setup.Board.ComeBack();
        await setup.PassAsync(_minute);

        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Library.List());
    }

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task The_monitor_never_asks_for_the_list_of_the_card_by_itself()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(_hour);
        await setup.PassAsync(_minute);
        await setup.Engine.CollectNowAsync(default);
        await setup.Engine.StopAsync(default);
        await setup.PassAsync(_hour);

        Assert.DoesNotContain("SYST:STOR:SD:LIS?", setup.Board.Commands);
    }

    [Fact]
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

    [Fact]
    public async Task A_file_of_another_program_can_be_copied_from_the_list()
    {
        await using var setup = new TestSetup();
        setup.Board.AddRecording(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero), _minute, [3], 10);
        await setup.ConnectAsync();

        await setup.Engine.ListCardAsync(default);
        await setup.Engine.FetchAsync(Assert.Single(setup.Engine.View().CardFiles!).Path, default);

        Assert.Equal("log_20261230_080000.bin", Assert.Single(setup.Library.List()).Name);
    }

    [Theory]
    [InlineData(new int[0], 10, 60)]
    [InlineData(new[] { 16 }, 10, 60)]
    [InlineData(new[] { 1, 1 }, 10, 60)]
    [InlineData(new[] { 1 }, 0, 60)]
    [InlineData(new[] { 1 }, 1001, 60)]
    [InlineData(new[] { 1 }, 10, 4)]
    public void A_plan_that_the_board_can_not_do_is_refused(int[] channels, int rate, int minutes) =>
        Assert.NotNull(new RecordingPlan { Channels = channels, RateHz = rate, CollectEveryMinutes = minutes }.FindFault(16));
}
