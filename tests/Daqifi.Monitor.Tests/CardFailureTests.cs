using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;

namespace Daqifi.Monitor.Tests;

public sealed class CardFailureTests
{
    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);

    [Theory(DisplayName = "INV-069, INV-071, INV-077: A board that lost its card and streams to nobody records on the card again")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_board_that_lost_its_card_records_on_the_card_again(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb);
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
        Assert.Null(setup.Engine.View().CardTrouble);
        await setup.PassMinutesAsync(rate == 1 ? 7 : 3);

        Assert.NotNull(setup.Engine.View().CardTrouble);
        Assert.Equal(HealthState.Gaps, Assert.Single(setup.Library.List()).Health!.State);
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
        await using var setup = await RecordingAsync();
        setup.Board.WritesNoNote = withoutNote;
        // At once, so that the first file is empty.
        setup.Board.FailWrite(TimeSpan.FromSeconds(4));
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

    [Theory(DisplayName = "INV-073, INV-074, INV-075: After three failures the samples come straight here, and later the card gets a try")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_three_failures_the_samples_come_straight_here(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb);
        setup.Board.CardLastsFor = TimeSpan.FromSeconds(20);

        await setup.PassMinutesAsync(3);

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

    [Fact(DisplayName = "INV-074: A card that fails again gets its next try after a longer time")]
    public async Task A_card_that_fails_again_gets_its_next_try_after_a_longer_time()
    {
        await using var setup = await RecordingAsync(plan: TestSetup.Plan(collectEvery: null));
        setup.Board.CardLastsFor = TimeSpan.FromSeconds(20);

        await setup.PassMinutesAsync(3 + 60 + 1);

        var view = setup.Engine.View();
        Assert.True(view.Current!.IsLive);
        Assert.Equal(TimeSpan.FromHours(2), view.CardTrouble!.DetourUntil - setup.Time.GetUtcNow());
        await setup.Engine.StopAsync(default);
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
        await setup.Engine.StopAsync(default);
        Assert.Contains(setup.Library.List(), r => r.IsLive);
    }

    [Theory(DisplayName = "INV-075, INV-076: When the connection breaks off, what arrived stays and the next file starts")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_connection_breaks_off_what_arrived_stays(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb, TestSetup.Plan() with { WithoutCard = true });
        await setup.PassMinutesAsync(10);
        setup.Board.CutConnection();
        await Task.Delay(100);

        await setup.PassMinutesAsync(2);

        Assert.True(setup.Engine.View().Current!.IsLive);
        Assert.Equal(601, setup.Engine.View().LiveRows);
        var first = Assert.Single(setup.Library.List());
        Assert.Equal(6001, (await setup.Library.GetPreviewAsync(first, default)).Rows);
        Assert.Equal(HealthState.Gaps, first.Health!.State);
        Assert.Contains("connection ended", first.Health.Text);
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
        await setup.Engine.StopAsync(default);
        // As the file was before its end.
        var path = setup.Library.PathOf(name);
        File.Move(path, path + ".live");

        var library = new RecordingLibrary(setup.Library.Folder);

        Assert.Equal(new FileInfo(path).Length, Assert.Single(library.List()).Size);
        Assert.Equal(HealthState.Gaps, (await library.CheckAsync(name, default)).State);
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

        await setup.Engine.StopAsync(default);
        Assert.True(setup.Board.WifiHasPower);
    }

    [Fact(DisplayName = "INV-085: Over USB the WiFi module is off while the card is read")]
    public async Task Over_USB_the_WiFi_module_is_off_while_the_card_is_read()
    {
        await using var setup = await RecordingAsync(isUsb: true);
        setup.Board.LosePower();
        await setup.PassMinutesAsync(1);
        await setup.PassMinutesAsync(61);
        await setup.Engine.StopAsync(default);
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
