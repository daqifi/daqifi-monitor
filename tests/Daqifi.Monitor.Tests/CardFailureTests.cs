using System.Text;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;

namespace Daqifi.Monitor.Tests;

public sealed class CardFailureTests
{
    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);

    [Fact(DisplayName = "INV-069, INV-071, INV-077: A board that lost its card and streams to nobody records on the card again")]
    public async Task A_board_that_lost_its_card_records_on_the_card_again()
    {
        await using var setup = await RecordingAsync(isUsb: true);
        await setup.PassMinutesAsync(10);
        setup.Board.LoseCard();

        await setup.PassMinutesAsync(1);

        Assert.True(setup.Board.Streaming);
        Assert.Equal(2, setup.Board.Interface);
        var view = setup.Engine.View();
        Assert.Contains("card not back 3000 ms", view.CardTrouble!.Text);
        Assert.Contains(view.Events, e => e.IsProblem && e.Text.Contains("switched its SD card off"));
        var recording = Assert.Single(setup.Library.List());
        Assert.Equal(HealthState.Gaps, recording.Health!.State);
        Assert.Contains("failed", recording.Health.Text);
    }

    [Fact(DisplayName = "INV-069: A board that stopped after the loss of its card is not taken for a loss of power")]
    public async Task A_board_that_stopped_after_the_loss_of_its_card_is_not_taken_for_a_loss_of_power()
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(10);
        setup.Board.LoseCard();
        setup.Board.EndRecording();

        await setup.PassMinutesAsync(1);

        Assert.NotNull(setup.Engine.View().CardTrouble);
        Assert.True(setup.Board.Streaming);
    }

    [Theory(DisplayName = "INV-069: A card that takes nothing is noticed within minutes, also when the board does not count the loss")]
    [InlineData(true, 100)]
    [InlineData(false, 100)]
    [InlineData(false, 1)]
    public async Task A_card_that_takes_nothing_is_noticed_within_minutes(bool countsLoss, int rate)
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { RateHz = rate });
        setup.Board.CountsLoss = countsLoss;
        await setup.PassMinutesAsync(10);
        setup.Board.StallCard();

        await setup.PassMinutesAsync(2);
        Assert.Equal(countsLoss, setup.Engine.View().CardTrouble is not null);
        await setup.PassMinutesAsync(rate == 1 ? 7 : 3);

        Assert.NotNull(setup.Engine.View().CardTrouble);
        await setup.StopAsync();
        Assert.Contains(setup.Library.List(), r => r is { IsLive: false, Health.State: HealthState.Gaps });
    }

    [Theory(DisplayName = "INV-069: A card has failed when it loses data at three looks in a row, and not before")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_card_has_failed_when_it_loses_data_at_three_looks_in_a_row(bool countsLoss)
    {
        await using var setup = await RecordingAsync(isUsb: true);
        // Without the count, the write errors are the only sign.
        setup.Board.CountsLoss = countsLoss;
        await setup.PassMinutesAsync(5);

        for (var i = 0; i < 2; i++)
        {
            await LoseAsync(looks: 2);
            await setup.PassMinutesAsync(1);
        }

        Assert.Null(setup.Engine.View().CardTrouble);
        Assert.Single(setup.Engine.View().Events, e => e.Text.Contains("This recording has gaps"));
        await LoseAsync(looks: 3);
        Assert.Contains("loses data", setup.Engine.View().CardTrouble!.Text);

        async Task LoseAsync(int looks)
        {
            for (var i = 0; i < looks; i++)
            {
                setup.Board.FailWrite(TimeSpan.FromSeconds(5));
                await setup.PassMinutesAsync(1);
            }
        }
    }

    [Theory(DisplayName = "INV-074: The trouble of a card is over after 30 minutes in which it took all data")]
    [InlineData(0)]
    [InlineData(20)]
    public async Task The_trouble_of_a_card_is_over_after_30_good_minutes(int minutesToALoss)
    {
        await using var setup = await RecordingAsync(isUsb: true);
        await setup.PassMinutesAsync(5);
        setup.Board.LoseCard();
        await setup.PassMinutesAsync(1);
        Assert.NotNull(setup.Engine.View().CardTrouble);

        if (minutesToALoss > 0)
        {
            await setup.PassMinutesAsync(minutesToALoss);
            setup.Board.FailWrite(TimeSpan.FromSeconds(5));
            await setup.PassMinutesAsync(1);
        }

        await setup.PassMinutesAsync(29);
        Assert.NotNull(setup.Engine.View().CardTrouble);
        await setup.PassMinutesAsync(2);
        Assert.Null(setup.Engine.View().CardTrouble);
    }

    [Fact(DisplayName = "INV-069, INV-150: A card that loses data keeps its recording while the disk takes no file")]
    public async Task A_card_that_loses_data_keeps_its_recording_while_the_disk_takes_no_file()
    {
        await using var setup = await RecordingAsync(isUsb: true);
        Directory.CreateDirectory(setup.StatePath + ".new");
        setup.Board.StallCard();
        await setup.PassMinutesAsync(8);
        Assert.True(setup.Board.Streaming);

        Directory.Delete(setup.StatePath + ".new");
        await setup.PassMinutesAsync(1);
        Assert.NotNull(setup.Engine.View().CardTrouble);
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-069: A slow recording that writes seldom is no trouble")]
    public async Task A_slow_recording_that_writes_seldom_is_no_trouble()
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { RateHz = 1 });
        await setup.PassMinutesAsync(59);
        Assert.Null(setup.Engine.View().CardTrouble);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.IsProblem);
    }

    [Theory(DisplayName = "INV-025, INV-077: Each file that the board began after a write error comes here")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_file_that_the_board_began_after_a_write_error_comes_here(bool withoutNote)
    {
        await using var setup = new TestSetup(isUsb: true);
        await setup.ConnectAsync();
        setup.Board.WritesNoNote = withoutNote;
        // At once, so that the first file is empty.
        setup.Started = () => setup.Board.FailWrite(TimeSpan.FromSeconds(4));
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Started = () => { };
        await setup.PassMinutesAsync(20);
        setup.Board.FailWrite(TimeSpan.FromSeconds(4));
        await setup.PassMinutesAsync(40);

        Assert.Equal(
            ["log_20261231_050000-1.bin", "log_20261231_050000-2.bin"],
            setup.Library.List().Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.All(setup.Library.List(), r =>
        {
            Assert.Equal(HealthState.Gaps, r.Health!.State);
            Assert.Contains("80 of 36000 samples are missing", r.Health.Text);
        });
        Assert.Null(setup.Engine.View().CardTrouble);
    }

    [Theory(DisplayName = "INV-005, INV-070: The USB stream of another program is left alone, also with the card off")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_USB_stream_of_another_program_is_left_alone(bool withCard)
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(20);
        setup.Board.EndRecording();
        setup.Board.StreamTo(0, withCard);
        await setup.PassMinutesAsync(30);

        Assert.True(setup.Board.Streaming);
        Assert.DoesNotContain("SYST:STR:STOP", setup.Board.Commands);
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
    }

    [Fact(DisplayName = "INV-088, INV-089: Over WiFi the first loss moves the recording to the computer")]
    public async Task Over_WiFi_the_first_loss_moves_the_recording_to_the_computer()
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(10);
        setup.Board.FailWrite(TimeSpan.FromSeconds(4));

        await setup.PassMinutesAsync(1);

        Assert.Equal(1, setup.Board.Interface);
        Assert.True(setup.Engine.View().Current!.IsLive);
        // The copy waits, because the board records nothing during it.
        Assert.Empty(setup.Library.List());

        await setup.PassMinutesAsync(61);
        var recordings = setup.Library.List();
        Assert.Equal(HealthState.Complete, Assert.Single(recordings, r => r.IsLive).Health!.State);
        Assert.Equal(2, recordings.Count(r => !r.IsLive));
        Assert.All(recordings.Where(r => !r.IsLive), r => Assert.Equal(HealthState.Gaps, r.Health!.State));
        // The card had its hour of rest.
        Assert.Equal(2, setup.Board.Interface);
    }

    [Fact(DisplayName = "INV-023, INV-089: A file that can not be read keeps neither the others nor their mark away")]
    public async Task A_file_that_can_not_be_read_keeps_neither_the_others_nor_their_mark_away()
    {
        await using var setup = new TestSetup(splitsAt: 200_000);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Board.FailedDownloads.Enqueue("read 16384");

        await setup.PassMinutesAsync(60);

        var arrived = setup.Library.List();
        Assert.Equal(2, arrived.Count);
        Assert.All(arrived, r =>
        {
            Assert.Equal(HealthState.Unknown, r.Health!.State);
            Assert.Contains("still on the SD card", r.Health.Text);
        });

        await setup.PassMinutesAsync(61);
        Assert.All(setup.Library.List(), r => Assert.Equal(HealthState.Complete, r.Health!.State));
        Assert.Equal(6, setup.Library.List().Count);
    }

    [Theory(DisplayName = "INV-022, INV-023: A file that ends the connection does not hold up the other files of its recording")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_that_ends_the_connection_does_not_hold_up_the_others(bool withoutNote)
    {
        await using var setup = new TestSetup(splitsAt: 200_000);
        setup.Board.WritesNoNote = withoutNote;
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        await setup.PassMinutesAsync(60);
        setup.Board.BrokenFile = "log_20261231_050000.bin";

        await setup.StopAsync();
        Assert.Empty(setup.Library.List());
        await setup.PassMinutesAsync(1);

        Assert.Equal(
            ["log_20261231_050000-1.bin", "log_20261231_050000-2.bin"],
            setup.Library.List().Select(r => r.Name).Order(StringComparer.Ordinal));
        await setup.PassMinutesAsync(1);
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("USB cable"));

        setup.Board.BrokenFile = null;
        await setup.PassMinutesAsync(61);
        Assert.Equal(3, setup.Library.List().Count);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text.Contains("not on the card"));
    }

    [Fact(DisplayName = "INV-022: A file that the card refuses for hours still comes, without a new recording")]
    public async Task A_file_that_the_card_refuses_for_hours_still_comes()
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(10);
        for (var i = 0; i < 5; i++)
        {
            setup.Board.FailedDownloads.Enqueue("read 16384");
        }

        await setup.StopAsync();
        await setup.PassMinutesAsync(30);
        // Three tries at once. The next ones come after 1 and 2 hours, and the one after 4 hours gets the file.
        Assert.Equal(2, setup.Board.FailedDownloads.Count);
        await setup.PassMinutesAsync(4 * 60);
        Assert.Empty(setup.Library.List());
        await setup.PassMinutesAsync(4 * 60);

        Assert.Equal(HealthState.Complete, Assert.Single(setup.Library.List()).Health!.State);
    }

    [Fact(DisplayName = "INV-022: A file that the card refused comes also when the clock goes back")]
    public async Task A_file_that_the_card_refused_comes_also_when_the_clock_goes_back()
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(10);
        for (var i = 0; i < 3; i++)
        {
            setup.Board.FailedDownloads.Enqueue("read 16384");
        }

        await setup.StopAsync();
        await setup.PassMinutesAsync(3);
        Assert.Empty(setup.Library.List());

        setup.Time.Off = TimeSpan.FromDays(-20);
        await setup.PassMinutesAsync(1);
        Assert.Single(setup.Library.List());
    }

    [Theory(DisplayName = "INV-031, INV-090: Stop does not wait for the copy, which follows with the next look")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_does_not_wait_for_the_copy(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb);
        await setup.PassMinutesAsync(10);
        var hold = new TaskCompletionSource();
        setup.Board.HoldsDownloads = hold.Task;

        await setup.Engine.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(setup.Board.Streaming);
        Assert.Empty(setup.Library.List());
        await setup.Engine.WaitForNextLookAsync(_minute, default).WaitAsync(TimeSpan.FromSeconds(5));
        hold.SetResult();
        await setup.Engine.TickAsync(default);
        Assert.Equal(HealthState.Complete, Assert.Single(setup.Library.List()).Health!.State);
        Assert.True(setup.Board.WifiHasPower);
    }

    [Theory(DisplayName = "INV-090: A stop during a copy is answered at once, and no recording starts after it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_during_a_copy_is_answered_at_once(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb);
        await setup.PassMinutesAsync(59);
        var hold = new TaskCompletionSource();
        setup.Board.HoldsDownloads = hold.Task;
        var look = setup.PassAsync(_minute);
        await TestSetup.Eventually(() => setup.Board.Commands.Any(c => c.StartsWith("SYST:STOR:SD:GET", StringComparison.Ordinal)));

        await setup.Engine.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        hold.SetResult();
        await look;

        Assert.False(setup.Board.Streaming);
        Assert.Null(setup.Engine.View().Plan);
        Assert.Single(setup.Library.List());
        Assert.True(setup.Board.WifiHasPower);
    }

    [Theory(DisplayName = "INV-073, INV-074, INV-075, INV-088: After three failures, or one over WiFi, the samples come straight here, and later the card gets a try")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_three_failures_the_samples_come_straight_here(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb);
        setup.Board.CardLastsFor = TimeSpan.FromSeconds(20);

        await setup.PassMinutesAsync(isUsb ? 3 : 1);

        var view = setup.Engine.View();
        Assert.True(view.Current!.IsLive);
        Assert.Equal(isUsb ? 0 : 1, setup.Board.Interface);
        Assert.NotNull(view.CardTrouble!.DetourUntil);
        await setup.PassMinutesAsync(55);
        Assert.Equal((55 * 600) + 1, setup.Engine.View().LiveRows);

        // The card is good again, but the monitor finds that out only after the hour.
        setup.Board.CardLastsFor = null;
        await setup.PassMinutesAsync(5);
        Assert.Equal(2, setup.Board.Interface);
        var live = Assert.Single(setup.Library.List(), r => r.IsLive);
        Assert.Equal(HealthState.Complete, live.Health!.State);
        Assert.Equal((60 * 600) + 1, (await setup.Library.GetPreviewAsync(live, default)).Rows);
        Assert.Equal(["AI0", "AI5"], (await setup.Library.GetPreviewAsync(live, default)).Series.Select(s => s.Name));

        await setup.PassMinutesAsync(35);
        Assert.Null(setup.Engine.View().CardTrouble);
    }

    // With 430 minutes, the end of the way around the card is soon less than eight hours ahead again.
    [Theory(DisplayName = "INV-074: A card gets its next try also when the clock goes back, and keeps the recording")]
    [InlineData(20 * 24 * 60)]
    [InlineData(430)]
    public async Task A_card_gets_its_next_try_also_when_the_clock_goes_back(int minutes)
    {
        await using var setup = await RecordingAsync(isUsb: true, plan: TestSetup.Plan(collectEvery: null));
        setup.Board.CardLastsFor = TimeSpan.FromSeconds(20);
        await setup.PassMinutesAsync(3);
        Assert.True(setup.Engine.View().Current!.IsLive);

        setup.Board.CardLastsFor = null;
        setup.Time.Off = TimeSpan.FromMinutes(-minutes);
        await setup.PassMinutesAsync(1);
        await StaysOnCardAsync(setup);
    }

    [Fact(DisplayName = "INV-074: A card that got its next try keeps the recording when the clock goes back after it")]
    public async Task A_card_that_got_its_next_try_keeps_the_recording_when_the_clock_goes_back()
    {
        await using var setup = await RecordingAsync(isUsb: true, plan: TestSetup.Plan(collectEvery: null));
        setup.Board.CardLastsFor = TimeSpan.FromSeconds(20);
        await setup.PassMinutesAsync(3);
        setup.Board.CardLastsFor = null;
        await setup.PassMinutesAsync(60);

        setup.Time.Off = TimeSpan.FromMinutes(-40);
        await StaysOnCardAsync(setup);
    }

    private static async Task StaysOnCardAsync(TestSetup setup)
    {
        var file = setup.Engine.View().Current!;
        Assert.False(file.IsLive);
        Assert.NotNull(setup.Engine.View().CardTrouble);
        for (var i = 0; i < 7; i++)
        {
            await setup.PassMinutesAsync(5);
            Assert.Equal(file.Name, setup.Engine.View().Current!.Name);
            Assert.Equal(2, setup.Board.Interface);
        }

        Assert.Null(setup.Engine.View().CardTrouble);
    }

    [Fact(DisplayName = "INV-074: A card that fails again gets its next try after a longer time")]
    public async Task A_card_that_fails_again_gets_its_next_try_after_a_longer_time()
    {
        await using var setup = await RecordingAsync(isUsb: true, plan: TestSetup.Plan(collectEvery: null));
        setup.Board.CardLastsFor = TimeSpan.FromSeconds(20);

        await setup.PassMinutesAsync(3 + 60 + 1);

        var view = setup.Engine.View();
        Assert.True(view.Current!.IsLive);
        Assert.InRange(view.CardTrouble!.DetourUntil!.Value - setup.Time.GetUtcNow(), TimeSpan.FromMinutes(119), TimeSpan.FromHours(2));
        await setup.StopAsync();
        Assert.False(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-072, INV-073: A card that is gone does not end the attempts, and the samples come straight here")]
    public async Task A_card_that_is_gone_does_not_end_the_attempts()
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(5);
        setup.Board.LoseCard();
        setup.Board.HasNoCard = true;

        await setup.PassMinutesAsync(4);

        Assert.True(setup.Engine.View().Current!.IsLive);
        Assert.DoesNotContain(setup.Board.Commands, c => c.Contains("DEL", StringComparison.Ordinal) || c.Contains("FOR", StringComparison.Ordinal) && !c.StartsWith("SYST:STR:FOR 0", StringComparison.Ordinal));
        await setup.StopAsync();
        Assert.Contains(setup.Library.List(), r => r.IsLive);
    }

    [Theory(DisplayName = "INV-075, INV-076: When the connection breaks off, what arrived stays and the next file starts")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_connection_breaks_off_what_arrived_stays(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb, TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(10);
        await setup.CutConnectionAsync();

        await setup.PassMinutesAsync(2);

        Assert.True(setup.Engine.View().Current!.IsLive);
        Assert.Equal(601, setup.Engine.View().LiveRows);
        var first = Assert.Single(setup.Library.List());
        Assert.Equal(6001, (await setup.Library.GetPreviewAsync(first, default)).Rows);
        Assert.Equal(HealthState.Gaps, first.Health!.State);
        Assert.Contains("connection ended", first.Health.Text);
        Assert.Contains(setup.Engine.View().Events, e => !e.IsProblem && e.Text == $"The recording goes on in the new file {setup.Engine.View().Current!.Name}.");
    }

    [Theory(DisplayName = "INV-076: After a broken connection the next file starts at once")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_broken_connection_the_next_file_starts_at_once(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb, TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(10);
        var first = setup.Engine.View().Current!.Name;

        setup.Board.CutConnection();
        await setup.Engine.WaitForNextLookAsync(60 * _minute, default).WaitAsync(TimeSpan.FromSeconds(30));
        await setup.PassAsync(TimeSpan.FromSeconds(1));

        Assert.NotEqual(first, setup.Engine.View().Current!.Name);
        Assert.NotNull(setup.Engine.View().LiveRows);
        Assert.Equal(_minute, setup.Engine.TakeWait(_minute));
    }

    [Fact(DisplayName = "INV-155: While the board is away after a broken connection, the tries come soon and then once a minute")]
    public async Task While_the_board_is_away_the_tries_come_soon_and_then_once_a_minute()
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(10);
        await setup.Board.GoOfflineAsync();
        await TestSetup.Eventually(() => setup.Engine.LiveHasEnded);

        var waits = new List<double>();
        for (var i = 0; i < 7; i++)
        {
            await setup.PassAsync(TimeSpan.FromSeconds(1));
            waits.Add(setup.Engine.TakeWait(_minute).TotalSeconds);
        }

        Assert.Equal([2, 4, 8, 16, 30, 60, 60], waits);
        // Not yet the message and the search after three usual looks.
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text.Contains("No board answers", StringComparison.Ordinal));

        setup.Board.ComeBack();
        await setup.PassAsync(_minute);
        Assert.NotNull(setup.Engine.View().LiveRows);
        Assert.Equal(_minute, setup.Engine.TakeWait(_minute));
    }

    [Fact(DisplayName = "INV-155: After a stop there are no more quick tries")]
    public async Task After_a_stop_there_are_no_more_quick_tries()
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(10);
        await setup.Board.GoOfflineAsync();
        await TestSetup.Eventually(() => setup.Engine.LiveHasEnded);
        await setup.PassAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(2), setup.Engine.TakeWait(_minute));

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));

        Assert.Equal(_minute, setup.Engine.TakeWait(_minute));
    }

    [Fact(DisplayName = "INV-155: A recording that breaks off within its first minute waits for the usual look")]
    public async Task A_recording_that_breaks_off_early_waits_for_the_usual_look()
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { WithoutCard = true });

        await setup.CutConnectionAsync();

        var look = setup.Engine.WaitForNextLookAsync(60 * _minute, default);
        Assert.NotSame(look, await Task.WhenAny(look, Task.Delay(300)));
        await setup.Board.GoOfflineAsync();
        await setup.PassAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(_minute, setup.Engine.TakeWait(_minute));
    }

    [Fact(DisplayName = "INV-076: A new recording after a broken connection is not told as the old one")]
    public async Task A_new_recording_after_a_broken_connection_is_not_the_old_one()
    {
        var plan = TestSetup.Plan() with { WithoutCard = true };
        await using var setup = await RecordingAsync(isUsb: true, plan);
        await setup.PassMinutesAsync(10);
        await setup.Board.GoOfflineAsync();
        await TestSetup.Eventually(() => setup.Engine.LiveHasEnded);
        await setup.PassMinutesAsync(2);
        setup.Board.ComeBack();
        await setup.Engine.StopAsync(default);

        await setup.Engine.StartAsync(plan with { Label = "another" }, default);

        Assert.Contains(setup.Engine.View().Events, e => e.Text.Contains("samples stopped coming", StringComparison.Ordinal));
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text.Contains("goes on", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "INV-075: When the disk reports a failure at the end, the file is closed and has all that arrived")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_disk_reports_a_failure_at_the_end_the_file_has_all_that_arrived(bool isDenied)
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(10);
        FileStream? written = null;
        setup.ToDisk = file =>
        {
            written = file;
            throw isDenied ? new UnauthorizedAccessException("Access is denied.") : new IOException("The disk failed.");
        };
        await setup.CutConnectionAsync();

        setup.ToDisk = file => file.Flush(flushToDisk: true);
        await setup.PassMinutesAsync(2);

        Assert.False(written!.CanWrite);
        Assert.True(setup.Board.Streaming);
        Assert.Equal(6001, (await setup.Library.GetPreviewAsync(Assert.Single(setup.Library.List()), default)).Rows);
    }

    [Theory(DisplayName = "INV-075, INV-076: When something else comes between the samples, what arrived stays and the next file starts")]
    [InlineData("**ERROR: -200,\"Execution error\"\r\n")]
    [InlineData("**")]
    [InlineData("\0\0\0")]
    public async Task When_something_else_comes_between_the_samples_the_next_file_starts(string something)
    {
        await using var setup = await RecordingAsync(isUsb: true, TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(10);
        setup.Board.BetweenSamples = Encoding.ASCII.GetBytes(something);
        await setup.PassAsync(_minute);
        await TestSetup.Eventually(() => setup.Engine.LiveHasEnded);

        await setup.PassMinutesAsync(2);

        Assert.True(setup.Engine.View().Current!.IsLive);
        Assert.InRange(setup.Engine.View().LiveRows!.Value, 601, 1801);
        var first = Assert.Single(setup.Library.List());
        Assert.InRange((await setup.Library.GetPreviewAsync(first, default)).Rows, 6001, 7801);
        Assert.Equal(HealthState.Gaps, first.Health!.State);
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("samples stopped coming", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-075: A restart of the monitor keeps what arrived")]
    public async Task A_restart_of_the_monitor_keeps_what_arrived()
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(10);

        setup.Restart();
        await setup.PassMinutesAsync(1);

        Assert.True(setup.Engine.View().Current!.IsLive);
        Assert.Equal(6001, (await setup.Library.GetPreviewAsync(Assert.Single(setup.Library.List()), default)).Rows);
    }

    [Fact(DisplayName = "INV-075: What arrived before the computer lost its power is a recording")]
    public async Task What_arrived_before_the_computer_lost_its_power_is_a_recording()
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(1);
        var name = setup.Engine.View().Current!.Name;
        var path = setup.Library.PathOf(name);
        var info = await File.ReadAllTextAsync(path + ".info.json");
        await setup.StopAsync();
        // As both files were before the end.
        File.Move(path, path + ".live");
        await File.WriteAllTextAsync(path + ".info.json", info);

        var library = new RecordingLibrary(setup.Library.Folder);

        Assert.Equal(new FileInfo(path).Length, Assert.Single(library.List()).Size);
        Assert.Equal(HealthState.Gaps, (await library.CheckAsync(name, isWhole: true, default)).State);
    }

    [Theory(DisplayName = "INV-013: Two recordings that start at the same time by the clock both stay")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_recordings_that_start_at_the_same_time_by_the_clock_both_stay(bool withoutCard)
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { WithoutCard = withoutCard });
        await setup.PassMinutesAsync(60);
        await setup.StopAsync();
        var first = setup.Library.List().Select(r => (r.Name, r.Size, r.Crc32, r.StartedAt)).ToList();
        var firstOnCard = setup.Board.Files.ToDictionary(f => f.Key, f => f.Value.ToArray());
        Assert.NotEmpty(first);

        // The clocks go back in autumn.
        setup.Time.Pass(TimeSpan.FromMinutes(-60));
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);
        await setup.PassMinutesAsync(1);
        await setup.StopAsync();

        var all = setup.Library.List().Select(r => (r.Name, r.Size, r.Crc32, r.StartedAt)).ToList();
        Assert.True(all.Count > first.Count);
        Assert.Subset(all.ToHashSet(), first.ToHashSet());
        Assert.All(firstOnCard, f => Assert.Equal(f.Value, setup.Board.Files[f.Key]));
    }

    [Fact(DisplayName = "INV-013: A second start at the same time that fails leaves the first recording as it is")]
    public async Task A_second_start_at_the_same_time_that_fails_leaves_the_first_recording_as_it_is()
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(1);
        await setup.StopAsync();
        var first = Assert.Single(setup.Library.List());

        setup.Time.Pass(TimeSpan.FromMinutes(-1));
        setup.Board.RefusesStart = true;
        await Assert.ThrowsAnyAsync<Exception>(() => setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default));

        Assert.Equal(first.Crc32, Assert.Single(setup.Library.List()).Crc32);
        Assert.Throws<InvalidOperationException>(() => setup.Library.BeginLive(
            new RecordingOrigin(first.Name, 10, null, null, null, []), first.Scaling!.ToConfiguration(), default));
        Assert.True(File.Exists(setup.Library.PathOf(first.Name)));
    }

    [Fact(DisplayName = "INV-077: A recording without a loss is complete")]
    public async Task A_recording_without_a_loss_is_complete()
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(60);
        Assert.Equal(new RecordingHealth(HealthState.Complete), Assert.Single(setup.Library.List()).Health);
    }

    [Fact(DisplayName = "INV-077: A recording that ended with the power is not called complete")]
    public async Task A_recording_that_ended_with_the_power_is_not_called_complete()
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(10);
        setup.Board.LosePower();
        await setup.PassMinutesAsync(1);

        Assert.Equal(HealthState.Gaps, Assert.Single(setup.Library.List()).Health!.State);
        Assert.Null(setup.Engine.View().CardTrouble);
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-033, INV-092: After a loss of power, the board is switched on and records on its card again")]
    public async Task After_a_loss_of_power_the_board_is_switched_on_and_records_again()
    {
        await using var setup = await RecordingAsync(isUsb: true);
        await setup.PassMinutesAsync(10);
        setup.Board.LosePower();
        Assert.True(setup.Board.IsInStandby);

        await setup.PassMinutesAsync(1);

        // With one look, on the card, with the module off and without a word of trouble.
        Assert.True(setup.Board.Streaming);
        Assert.Equal(2, setup.Board.Interface);
        Assert.False(setup.Board.WifiHasPower);
        Assert.Null(setup.Engine.View().CardTrouble);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text.Contains("refused"));
        Assert.Equal(HealthState.Gaps, Assert.Single(setup.Library.List()).Health!.State);
        Assert.Equal(0, setup.Board.CardReadsWithWifi);
    }

    [Theory(DisplayName = "INV-025, INV-093: The file that a loss of power ended comes here, also when the note does not have it")]
    [InlineData(false, 0, 1)]
    [InlineData(true, 0, 1)]
    [InlineData(true, 1, 3)]
    public async Task The_file_that_a_loss_of_power_ended_comes_here(bool isUsb, int folder, int files)
    {
        await using var setup = new TestSetup(splitsAt: files == 1 ? 10_000_000 : 200_000, isUsb: isUsb);
        setup.Board.Folder = folder;
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(59);
        setup.Board.LosePower();
        Assert.Equal(files, setup.Recordings().Length);

        await setup.PassMinutesAsync(1);

        var cut = setup.Library.List();
        Assert.Equal(files, cut.Count);
        Assert.All(cut, r =>
        {
            Assert.Equal(HealthState.Gaps, r.Health!.State);
            Assert.Contains("stopped by itself", r.Health.Text);
            Assert.Equal("Greenhouse", r.Label);
        });
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-093: A file that a loss of power left empty is reported")]
    public async Task A_file_that_a_loss_of_power_left_empty_is_reported()
    {
        await using var setup = await RecordingAsync(isUsb: true);
        setup.Board.LosePower();
        setup.Board.AddFile("DAQiFi/log_20261231_050000.bin", []);

        await setup.PassMinutesAsync(1);

        Assert.Empty(setup.Library.List());
        Assert.Single(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("empty on the card"));
        Assert.True(setup.Board.Streaming);
    }

    [Theory(DisplayName = "INV-092: A board in standby is switched on for the start of a recording")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_board_in_standby_is_switched_on_for_the_start(bool withoutCard)
    {
        await using var setup = new TestSetup(isUsb: true);
        setup.Board.LosePower();
        await setup.ConnectAsync();
        // Nobody asked for it yet.
        Assert.True(setup.Board.IsInStandby);

        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);

        Assert.True(setup.Board.Streaming);
        Assert.Equal(withoutCard ? 0 : 2, setup.Board.Interface);
        Assert.Null(setup.Engine.View().CardTrouble);
    }

    [Fact(DisplayName = "INV-078: Over USB the WiFi module is off while the board records")]
    public async Task Over_USB_the_WiFi_module_is_off_while_the_board_records()
    {
        await using var setup = await RecordingAsync(isUsb: true);
        Assert.False(setup.Board.WifiHasPower);
        // After a loss of power, the module is on.
        setup.Board.LosePower();
        await setup.PassMinutesAsync(1);
        Assert.False(setup.Board.WifiHasPower);

        await setup.StopAsync();
        Assert.True(setup.Board.WifiHasPower);
    }

    [Fact(DisplayName = "INV-085: Over USB the WiFi module is off while the card is read")]
    public async Task Over_USB_the_WiFi_module_is_off_while_the_card_is_read()
    {
        await using var setup = await RecordingAsync(isUsb: true);
        setup.Board.LosePower();
        await setup.PassMinutesAsync(1);
        await setup.PassMinutesAsync(61);
        await setup.StopAsync();
        await setup.Engine.ListCardAsync(default);
        var file = setup.Engine.View().CardFiles![0];
        await setup.Engine.FetchAsync(file.Path, default);

        Assert.Equal(0, setup.Board.CardReadsWithWifi);
        Assert.True(setup.Board.WifiHasPower);
    }

    [Theory(DisplayName = "INV-086: A card that refuses the first starts still gets the recording")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_card_that_refuses_the_first_starts_still_gets_the_recording(bool isUsb)
    {
        await using var setup = new TestSetup(isUsb: isUsb);
        await setup.ConnectAsync();
        setup.Board.CardRefusals = 2;
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        Assert.True(setup.Board.Streaming);
        Assert.Equal(2, setup.Board.Interface);
        await setup.PassMinutesAsync(61);
        Assert.Equal(HealthState.Complete, Assert.Single(setup.Library.List()).Health!.State);
    }

    [Theory(DisplayName = "INV-086: When the card refuses every start, the samples come straight here")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_card_refuses_every_start_the_samples_come_straight_here(bool isUsb)
    {
        await using var setup = new TestSetup(isUsb: isUsb);
        await setup.ConnectAsync();
        setup.Board.CardRefusals = 3;
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        Assert.True(setup.Board.Streaming);
        Assert.Equal(isUsb ? 0 : 1, setup.Board.Interface);
        Assert.NotNull(setup.Engine.View().Plan);
        Assert.NotNull(setup.Engine.View().CardTrouble);

        // The card gets its next try after an hour.
        await setup.PassMinutesAsync(62);
        Assert.Equal(2, setup.Board.Interface);
    }

    [Theory(DisplayName = "INV-087: With the WiFi module on, no recording goes to the card over USB")]
    [InlineData(3, 2)]
    [InlineData(1000, 0)]
    public async Task With_the_WiFi_module_on_no_recording_goes_to_the_card_over_USB(int refusals, int streamsTo)
    {
        await using var setup = new TestSetup(isUsb: true);
        await setup.ConnectAsync();
        setup.Board.WifiOffRefusals = refusals;
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        Assert.True(setup.Board.Streaming);
        Assert.Equal(streamsTo, setup.Board.Interface);
        Assert.Equal(streamsTo == 0, setup.Board.WifiHasPower);
    }

    [Fact(DisplayName = "INV-087: A restarted board that keeps its WiFi module on records to the computer")]
    public async Task A_restarted_board_that_keeps_its_WiFi_module_on_records_to_the_computer()
    {
        await using var setup = await RecordingAsync(isUsb: true);
        setup.Board.LosePower();
        setup.Board.WifiOffRefusals = 1000;
        for (var i = 0; i < 5; i++)
        {
            await setup.PassMinutesAsync(1);
            Assert.False(setup.Board is { Streaming: true, Interface: 2 });
        }

        Assert.True(setup.Board.Streaming);
        Assert.Equal(0, setup.Board.Interface);
    }

    [Fact(DisplayName = "INV-078: Over WiFi the module stays on")]
    public async Task Over_WiFi_the_module_stays_on()
    {
        await using var setup = await RecordingAsync();
        await setup.PassMinutesAsync(61);
        Assert.DoesNotContain(setup.Board.Commands, c => c.Contains("LAN:POW", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-005: Over USB, the stream of another program keeps a board from being chosen")]
    public async Task Over_USB_the_stream_of_another_program_keeps_a_board_from_being_chosen()
    {
        await using var setup = new TestSetup(isUsb: true);
        setup.Board.StreamTo(0);

        await Assert.ThrowsAsync<MonitorException>(setup.ConnectAsync);

        Assert.True(setup.Board.Streaming);
    }

    private static async Task<TestSetup> RecordingAsync(bool isUsb = false, RecordingPlan? plan = null)
    {
        var setup = new TestSetup(isUsb: isUsb);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(plan ?? TestSetup.Plan(), default);
        return setup;
    }
}
