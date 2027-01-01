using System.Text.Json.Nodes;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Tests;

/// <summary>A stop is only for the recording of the monitor, however another stream came to be on the board.</summary>
public class OwnStreamTests
{
    private const string Stop = "SYST:STR:STOP";

    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);

    [Theory(DisplayName = "INV-005, INV-099: The greeting over USB stops no stream of another program")]
    [InlineData(0)]
    [InlineData(3)]
    public async Task The_greeting_over_USB_stops_no_stream_of_another_program(int target)
    {
        await using var setup = await RecordingAsync(isUsb: true);
        setup.Time.Pass(TimeSpan.FromSeconds(2));
        setup.Board.EndRecording();
        setup.Board.StreamTo(target, withCard: target == 3);

        await AssertLeftAloneAsync(setup);
    }

    [Theory(DisplayName = "INV-005, INV-099: After a recording that came straight here, another stream over WiFi is left alone")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task After_a_live_recording_another_stream_over_WiFi_is_left_alone(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb, TestSetup.Plan() with { WithoutCard = true });
        setup.Board.CutConnection();
        setup.Restart();
        setup.Time.Pass(TimeSpan.FromSeconds(10));
        setup.Board.EndRecording();
        setup.Board.StreamTo(1, withCard: false);

        await AssertLeftAloneAsync(setup);
    }

    [Fact(DisplayName = "INV-005: Without a recording of its own, the monitor stops no recording of another program")]
    public async Task Without_a_recording_of_its_own_the_monitor_stops_nothing()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Board.StreamTo(2);

        await AssertLeftAloneAsync(setup);
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default, isCertain: true));
        Assert.DoesNotContain(Stop, setup.Board.Commands);
    }

    [Theory(DisplayName = "INV-005, INV-070, INV-099: The next recording of another program is not ours, also when it lost its card")]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task The_next_recording_of_another_program_is_not_ours(bool isUsb, bool losesCard, bool keepsMark)
    {
        await using var setup = await RecordingAsync(isUsb);
        setup.Time.Pass(TimeSpan.FromSeconds(keepsMark ? 5 : 2));
        setup.Board.EndRecording();
        if (keepsMark)
        {
            // A program that does not set the largest file.
            setup.Board.StreamTo(2);
        }
        else
        {
            await using var session = await setup.SessionAsync();
            await new Board(session).StartRecordingAsync(new RecordingRequest([0, 5], false, 10, "theirs.bin"), default);
        }

        setup.Time.Pass(TimeSpan.FromSeconds(7));
        if (losesCard)
        {
            setup.Board.LoseCard();
        }

        await AssertLeftAloneAsync(setup, stopsBefore: 0);
    }

    [Theory(DisplayName = "INV-005, INV-099: A stream that can have begun after the last look is not ours, however long ago that was")]
    [InlineData(60, 36_000, true, false)]
    [InlineData(60, 36_000, false, false)]
    [InlineData(10, 3_660, true, false)]
    [InlineData(10, 3_660, false, false)]
    [InlineData(2, 7, true, false)]
    [InlineData(60, 36_000, true, true)]
    [InlineData(10, 3_660, false, true)]
    public async Task A_stream_that_can_have_begun_after_the_last_look_is_not_ours(int age, int gap, bool stops, bool isLive)
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan() with { WithoutCard = isLive });
        if (isLive)
        {
            var saved = File.ReadAllText(setup.StatePath);
            setup.Engine.Dispose();
            File.WriteAllText(setup.StatePath, saved);
            setup.Restart();
        }

        setup.Time.Pass(TimeSpan.FromSeconds(age));
        setup.Board.EndRecording();
        setup.Board.StreamTo(isLive ? 1 : 2, withCard: !isLive);
        setup.Time.Pass(TimeSpan.FromSeconds(gap));
        if (isLive)
        {
            // The samples until now went to the other program.
            using var other = new System.Net.Sockets.TcpClient("127.0.0.1", setup.Board.Port);
            var reading = other.GetStream().CopyToAsync(Stream.Null);
            await TestSetup.Eventually(() => setup.Board.SentRows <= gap * 10 + 1);
            other.Close();
            try
            {
                // A closed connection can end the reader with or without an error.
                await reading;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        var before = setup.Board.Commands.Count;

        if (stops)
        {
            await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        }
        else
        {
            await setup.PassAsync(TimeSpan.Zero);
            await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.CollectNowAsync(default));
        }

        Assert.True(setup.Board.Streaming);
        Assert.True(setup.Engine.View().Current!.IsInDoubt);
        Assert.DoesNotContain(setup.Board.Commands.Skip(before), c => c == Stop || c.StartsWith("SYST:STR:START ", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "INV-005, INV-099: A faster recording of another program is not ours when its samples happen to fit")]
    [InlineData(20, 1, 6, true)]
    [InlineData(20, 1, 6, false)]
    [InlineData(11, 0, 60, true)]
    [InlineData(11, 0, 60, false)]
    public async Task A_faster_recording_is_not_ours_when_its_samples_fit(int rate, int pause, int seconds, bool stops)
    {
        await using var setup = await RecordingAsync(isUsb: false);
        setup.Board.EndRecording();
        setup.Time.Skip(TimeSpan.FromSeconds(pause));
        await using (var session = await setup.SessionAsync())
        {
            // Without a largest file size, so our mark stays.
            await session.DoAsync("SYST:STR:INT 2", default);
            await session.DoAsync("SYST:STOR:SD:FILE \"theirs.bin\"", default);
            await session.DoAsync($"SYST:STR:START {rate}", default);
        }

        setup.Time.Skip(TimeSpan.FromSeconds(seconds));
        var before = setup.Board.Commands.Count;

        if (stops)
        {
            await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        }
        else
        {
            await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.CollectNowAsync(default));
            await setup.PassAsync(_hour);
        }

        Assert.True(setup.Board.Streaming);
        Assert.True(setup.Engine.View().Current!.IsInDoubt);
        Assert.DoesNotContain(setup.Board.Commands.Skip(before), c => c == Stop || c.StartsWith("SYST:STR:START ", StringComparison.Ordinal));
    }

    /// <summary>The clock of the computer is wrong, or was set, while the monitor was off or while it runs.</summary>
    [Theory(DisplayName = "INV-005, INV-099: A clock that is set makes no other recording ours")]
    [InlineData(3, -3, true, true)]
    [InlineData(3, -6, true, false)]
    [InlineData(7, -3, true, false)]
    [InlineData(3, -3, false, true)]
    [InlineData(3, -6, false, false)]
    [InlineData(7, -3, false, false)]
    [InlineData(60, -3600, true, true)]
    [InlineData(60, 3600, true, false)]
    public async Task A_clock_that_is_set_makes_no_other_recording_ours(int seconds, int off, bool restarts, bool stops)
    {
        await using var setup = await RecordingAsync(isUsb: false);
        if (restarts)
        {
            setup.Engine.Dispose();
        }

        await ReplaceAsync(setup, seconds);
        setup.Time.Off = TimeSpan.FromSeconds(off);
        if (restarts)
        {
            setup.Restart();
        }

        await AssertNothingEndsItAsync(setup, stops);
    }

    [Theory(DisplayName = "INV-005, INV-099: After a restart of the computer, another recording is not ours, whatever its clock says")]
    [InlineData(3, -3, true)]
    [InlineData(7, -3, false)]
    [InlineData(60, -60, true)]
    [InlineData(60, 0, false)]
    public async Task After_a_restart_of_the_computer_another_recording_is_not_ours(int seconds, int off, bool stops)
    {
        await using var setup = await RecordingAsync(isUsb: false);
        setup.Engine.Dispose();
        await ReplaceAsync(setup, seconds);
        setup.Time.Off = TimeSpan.FromSeconds(off);
        setup.Time.RestartComputer();
        // The new start of the computer lasts longer than the first one did until the last look.
        setup.Restart();

        await AssertNothingEndsItAsync(setup, stops);
    }

    [Theory(DisplayName = "INV-099, INV-123: After a restart of the computer the monitor knows its own recording")]
    [InlineData(false, 36_000)]
    [InlineData(true, 36_000)]
    [InlineData(false, 3)]
    [InlineData(false, 777)]
    public async Task After_a_restart_of_the_computer_the_monitor_knows_its_own_recording(bool isUsb, int seconds)
    {
        await using var setup = await RecordingAsync(isUsb, TestSetup.Plan(collectEvery: null));
        setup.Engine.Dispose();
        setup.Time.Pass(TimeSpan.FromSeconds(seconds));
        setup.Time.RestartComputer();
        setup.Restart();
        var before = setup.Board.Commands.Count;
        await setup.PassAsync(_minute);

        Assert.False(setup.Engine.View().Current!.IsInDoubt);
        Assert.DoesNotContain(setup.Board.Commands.Skip(before), c => c == Stop);

        // And again, from the values of the look after the restart.
        setup.Time.RestartComputer();
        setup.Restart();
        await setup.StopAsync();

        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Library.List());
    }

    [Theory(DisplayName = "INV-005, INV-123: After a restart of the computer, a recording that replaced ours without a stop is not ours")]
    [InlineData(3)]
    [InlineData(102)]
    [InlineData(3_600)]
    public async Task A_recording_that_replaced_ours_without_a_stop_is_not_ours(int seconds)
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        setup.Engine.Dispose();
        setup.Time.Pass(TimeSpan.FromSeconds(seconds));
        setup.Board.StreamTo(2);
        setup.Time.Pass(10 * _hour);
        setup.Time.RestartComputer();
        setup.Restart();

        await AssertNothingEndsItAsync(setup, stops: true);
    }

    [Fact(DisplayName = "INV-099, INV-123: After 20 hours without a look, the monitor knows a recording that it saw for a moment")]
    public async Task After_20_hours_the_monitor_knows_a_recording_that_it_saw_for_a_moment()
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        setup.Restart();
        setup.Time.Pass(20 * _hour);

        await setup.StopAsync();

        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Library.List());
    }

    [Theory(DisplayName = "INV-005, INV-123: A recording that began exactly one or more turns of the board's counter after ours is not ours")]
    [InlineData(1, 60, true, true)]
    [InlineData(1, 60, true, false)]
    [InlineData(1, 60, false, true)]
    [InlineData(1, 60, false, false)]
    [InlineData(3, 36_000, true, true)]
    [InlineData(1, 1_000_000, true, true)]
    public async Task A_recording_one_turn_of_the_counter_later_is_not_ours(int turns, int seconds, bool restarts, bool stops)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        var start = setup.Time.GetUtcNow();
        setup.Started = () => start = setup.Time.GetUtcNow();
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        setup.Engine.Dispose();
        var turn = TimeSpan.FromSeconds(4_294_967_296.0 / 42_000_000);
        setup.Time.Skip(start + (turns * turn) - setup.Time.GetUtcNow());
        setup.Board.StreamTo(2);
        setup.Time.Skip(TimeSpan.FromSeconds(seconds));
        if (restarts)
        {
            setup.Time.RestartComputer();
        }

        setup.Restart();

        await AssertNothingEndsItAsync(setup, stops);
    }

    [Theory(DisplayName = "INV-123: With a wrong clock after a restart the recording goes on, and with the right one the monitor knows it")]
    [InlineData(-36_000)]
    [InlineData(300)]
    [InlineData(90_000_000)]
    [InlineData(0)]
    public async Task With_a_wrong_clock_the_monitor_waits_for_the_right_one(int off)
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        setup.Time.Pass(_minute);
        setup.Time.IsSynced = false;
        setup.Time.Off = TimeSpan.FromSeconds(off);
        setup.Time.RestartComputer();
        setup.Restart();
        await setup.PassAsync(_minute);
        Assert.True(setup.Engine.View().Current!.IsInDoubt);
        Assert.True(setup.Board.Streaming);

        // The network tells the computer the time.
        setup.Time.IsSynced = true;
        setup.Time.Off = TimeSpan.Zero;
        await setup.PassAsync(_minute);

        Assert.False(setup.Engine.View().Current!.IsInDoubt);
        await setup.StopAsync();
        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Library.List());
    }

    [Theory(DisplayName = "INV-005, INV-123: With a clock that is wrong by just the missing time, a recording that began one turn later is not ours")]
    [InlineData(40_000, -60, false, false)]
    [InlineData(60, -95, false, false)]
    [InlineData(60, 102, false, false)]
    [InlineData(40_000, -60, false, true)]
    [InlineData(40_000, -60, true, false)]
    [InlineData(40_000, -32, true, true)]
    public async Task With_a_clock_wrong_by_the_missing_time_a_recording_one_turn_later_is_not_ours(
        int seconds, int off, bool wasSynced, bool isSynced)
    {
        foreach (var what in new[] { "collection", "stop", "collect now" })
        {
            await using var setup = new TestSetup();
            await setup.ConnectAsync();
            setup.Time.IsSynced = wasSynced;
            var start = setup.Time.GetUtcNow();
            setup.Started = () => start = setup.Time.GetUtcNow();
            await setup.Engine.StartAsync(TestSetup.Plan(), default);
            setup.Engine.Dispose();
            setup.Time.Skip(start + TimeSpan.FromSeconds(4_294_967_296.0 / 42_000_000) - setup.Time.GetUtcNow());
            setup.Board.StreamTo(2);
            setup.Time.Skip(TimeSpan.FromSeconds(seconds));
            setup.Time.Off = TimeSpan.FromSeconds(off);
            setup.Time.IsSynced = isSynced;
            setup.Time.RestartComputer();
            setup.Restart();

            if (what == "collection")
            {
                var before = setup.Board.Commands.Count;
                await setup.PassAsync(TimeSpan.Zero);
                await setup.PassAsync(_hour);

                Assert.True(setup.Board.Streaming);
                Assert.True(setup.Engine.View().Current!.IsInDoubt);
                Assert.DoesNotContain(setup.Board.Commands.Skip(before), c => c == Stop);
            }
            else
            {
                await AssertNothingEndsItAsync(setup, stops: what == "stop");
            }
        }
    }

    [Theory(DisplayName = "INV-005, INV-123: A recording one turn later is not ours when both clocks of the computer and the board's own are as wrong as they can be")]
    [InlineData(80_000, 14, 30)]
    [InlineData(47_000, 16, 23)]
    [InlineData(10_000, 16, 5)]
    public async Task With_all_errors_together_a_recording_one_turn_later_is_not_ours(int seconds, int off, int boardAhead)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Time.Off = TimeSpan.FromSeconds(off);
        var start = setup.Time.GetUtcNow();
        setup.Started = () => start = setup.Time.GetUtcNow();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        setup.Engine.Dispose();
        setup.Time.Skip(start + TimeSpan.FromSeconds(4_294_967_296.0 / 42_000_000) - setup.Time.GetUtcNow());
        setup.Board.StreamTo(2);
        setup.Time.Skip(TimeSpan.FromSeconds(seconds));
        setup.Time.BoardAhead = TimeSpan.FromSeconds(boardAhead);
        setup.Time.Off = TimeSpan.FromSeconds(-off);
        setup.Time.RestartComputer();
        setup.Restart();
        var before = setup.Board.Commands.Count;

        await setup.PassAsync(TimeSpan.Zero);

        Assert.True(setup.Engine.View().Current!.IsInDoubt);
        Assert.DoesNotContain(setup.Board.Commands.Skip(before), c => c == Stop);
    }

    [Theory(DisplayName = "INV-124: Without the choice of the owner, nothing ends a recording after a restart of the computer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_the_choice_nothing_ends_a_recording_after_a_restart(bool isOldPlan)
    {
        foreach (var what in new[] { "collection", "stop", "collect now" })
        {
            await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan() with { GoesOnAfterRestart = false });
            setup.Engine.Dispose();
            if (isOldPlan)
            {
                var state = JsonNode.Parse(await File.ReadAllTextAsync(setup.StatePath))!;
                Assert.True(state["plan"]!.AsObject().Remove("goesOnAfterRestart"));
                Assert.True(state["current"]!.AsObject().Remove("goesOnAfterRestart"));
                await File.WriteAllTextAsync(setup.StatePath, state.ToJsonString());
            }

            setup.Time.Pass(2 * _hour);
            setup.Time.RestartComputer();
            setup.Restart();
            if (what == "collection")
            {
                var before = setup.Board.Commands.Count;
                await setup.PassAsync(TimeSpan.Zero);
                await setup.PassAsync(_hour);

                Assert.True(setup.Board.Streaming);
                Assert.True(setup.Engine.View().Current!.IsInDoubt);
                Assert.DoesNotContain(setup.Board.Commands.Skip(before), c => c == Stop);
            }
            else
            {
                await AssertNothingEndsItAsync(setup, stops: what == "stop");
            }

            await setup.Engine.StopAsync(default, isCertain: true);
            await setup.PassAsync(TimeSpan.Zero);
            Assert.Single(setup.Library.List());
        }
    }

    [Theory(DisplayName = "INV-123: After 13 hours without a look and a restart, the clock proves nothing any more")]
    [InlineData(13, false)]
    [InlineData(14, true)]
    public async Task After_a_long_time_and_a_restart_the_clock_proves_nothing(int hours, bool isInDoubt)
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        setup.Engine.Dispose();
        setup.Time.Pass(hours * _hour);
        setup.Time.RestartComputer();
        setup.Restart();

        await setup.PassAsync(TimeSpan.Zero);

        Assert.Equal(isInDoubt, setup.Engine.View().Current!.IsInDoubt);
    }

    [Theory(DisplayName = "INV-123: After a slow answer the monitor asks again, up to three times at one look")]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1_000, true)]
    public async Task After_a_slow_answer_the_monitor_asks_again(int slowAnswers, bool isInDoubt)
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        setup.Time.Pass(_minute);
        setup.Time.RestartComputer();
        setup.Restart();
        var before = setup.Board.Commands.Count;
        setup.Board.StateTold = () =>
        {
            if (slowAnswers-- > 0)
            {
                setup.Time.Skip(TimeSpan.FromSeconds(3));
            }
        };

        await setup.PassAsync(_minute);

        Assert.Equal(isInDoubt, setup.Engine.View().Current!.IsInDoubt);
        Assert.InRange(setup.Board.Commands.Skip(before).Count(c => c == "SYST:SYSInfoPB?"), 1, 4);
    }

    [Fact(DisplayName = "INV-123: A clock counts only when it followed a time server at the last look too")]
    public async Task A_clock_counts_only_when_it_followed_a_time_server_at_the_last_look_too()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Time.IsSynced = false;
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        setup.Time.IsSynced = true;
        setup.Time.Pass(_minute);
        setup.Time.RestartComputer();
        setup.Restart();

        await AssertNothingEndsItAsync(setup, stops: true);
    }

    [Fact(DisplayName = "INV-123: Only Linux is asked whether the clock follows a time server")]
    public void Only_Linux_is_asked_whether_the_clock_follows_a_time_server() =>
        Assert.True(OperatingSystem.IsLinux() || !RunTime.IsClockSynced());

    // The counter of the board: 42 MHz, and 42,000 counts from one sample to the next.
    [Theory(DisplayName = "INV-123: A starting stamp proves a stream only when the numbers of the board are exact enough")]
    [InlineData(1_000, 0, 0, true)]
    [InlineData(1_000, 840, 0, true)]
    [InlineData(1_000, -840, 0, true)]
    [InlineData(1_000, 841, 0, false)]
    [InlineData(1_000, 21_000, 0, false)]
    [InlineData(1_000, 42_000, 0, false)]
    [InlineData(1_000, 42_000, 1, true)]
    [InlineData(5_000_000_000, 0, 0, true)]
    [InlineData(5_000_000_000, 42_000, 0, false)]
    [InlineData(1_000, 0, 2_000, true)]
    [InlineData(1_000, 0, 2_001, false)]
    public void A_starting_stamp_needs_exact_numbers(long samples, int off, int spread, bool fits)
    {
        const uint PerSample = 42_000;
        var earlier = new StreamClock(4_000_000_000, 5_000, 5_000, PerSample, 42_000_000);
        var now = new StreamClock(
            unchecked((uint)(4_000_000_000 + (samples * PerSample) + off)), 5_000 + samples, 5_000 + samples + spread, PerSample, 42_000_000);

        Assert.Equal(fits, now.After(earlier) is not null);
        Assert.Null((now with { PerSample = PerSample + 4 }).After(earlier));
    }

    [Fact(DisplayName = "INV-123: Each look that fits leaves fewer possible numbers of samples")]
    public void Each_look_that_fits_leaves_fewer_possible_numbers()
    {
        // At the first look, 5,040 samples were right, and at the second one 65,010.
        var first = new StreamClock(0, 5_000, 5_100, 42_000, 42_000_000);
        var second = new StreamClock(unchecked((uint)((65_010L - 5_040) * 42_000)), 65_000, 65_120, 42_000, 42_000_000);

        var known = second.After(first)!;

        Assert.Equal((65_000, 65_070), (known.First, known.Last));
    }

    [Theory(DisplayName = "INV-099, INV-100, INV-123: Without a starting stamp the recording goes on after a restart of the computer, and the owner can stop it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_starting_stamp_the_owner_decides(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb, TestSetup.Plan(collectEvery: null));
        setup.Board.TellsStamps = false;
        await setup.PassAsync(_minute);
        setup.Time.RestartComputer();
        setup.Restart();
        await setup.PassAsync(10 * _hour);

        Assert.True(setup.Board.Streaming);
        Assert.True(setup.Engine.View().Current!.IsInDoubt);
        await setup.Engine.StopAsync(default, isCertain: true);
        await setup.PassAsync(TimeSpan.Zero);

        Assert.False(setup.Board.Streaming);
        Assert.Single(setup.Library.List());
    }

    [Theory(DisplayName = "INV-099: A clock that is set does not hide the monitor's own recording from it")]
    [InlineData(-3600)]
    [InlineData(3600)]
    public async Task A_clock_that_is_set_does_not_hide_our_own_recording(int off)
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        await setup.PassAsync(5 * _minute);
        await setup.PassAsync(5 * _hour);
        setup.Time.Off = TimeSpan.FromSeconds(off);
        setup.Restart();

        await setup.PassAsync(_minute);

        Assert.False(setup.Engine.View().Current!.IsInDoubt);
        await setup.StopAsync();
        Assert.False(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-099: The time since the start of the computer goes on")]
    public async Task The_time_since_the_start_of_the_computer_goes_on()
    {
        var first = RunTime.Read();
        await Task.Delay(50);
        var second = RunTime.Read();

        Assert.NotNull(first);
        Assert.NotEmpty(first.Start);
        Assert.Equal(first.Start, second!.Start);
        Assert.InRange(second.Passed - first.Passed, TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>Another program ends the recording, and a second later it records at the same rate and with our mark.</summary>
    private static async Task ReplaceAsync(TestSetup setup, int seconds)
    {
        setup.Board.EndRecording();
        setup.Time.Skip(TimeSpan.FromSeconds(1));
        await using (var session = await setup.SessionAsync())
        {
            await session.DoAsync("SYST:STR:INT 2", default);
            await session.DoAsync("SYST:STOR:SD:FILE \"theirs.bin\"", default);
            await session.DoAsync("SYST:STR:START 10", default);
        }

        setup.Time.Skip(TimeSpan.FromSeconds(seconds - 1));
    }

    private static async Task AssertNothingEndsItAsync(TestSetup setup, bool stops)
    {
        var before = setup.Board.Commands.Count;
        await Assert.ThrowsAsync<MonitorException>(() => stops ? setup.Engine.StopAsync(default) : setup.Engine.CollectNowAsync(default));
        await setup.PassAsync(_hour);

        Assert.True(setup.Board.Streaming);
        Assert.True(setup.Engine.View().Current!.IsInDoubt);
        Assert.DoesNotContain(setup.Board.Commands.Skip(before), c => c == Stop || c.StartsWith("SYST:STR:START ", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-036, INV-099: A board that takes the address before the stream starts gets no recording")]
    public async Task A_board_that_takes_the_address_before_the_stream_starts_gets_no_recording()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        var opened = 0;
        setup.Opening = () => setup.Board.SerialNumber = ++opened > 1 ? 99 : 1234u;

        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default));

        Assert.Equal(99u, setup.Board.SerialNumber);
        Assert.False(setup.Board.Streaming);
        Assert.DoesNotContain(setup.Board.Commands, c => c.StartsWith("SYST:STR:START ", StringComparison.Ordinal) || c.StartsWith("SYST:STOR:SD:MAXS ", StringComparison.Ordinal));
        Assert.Null(setup.Engine.View().Current);
        Assert.Empty(setup.Library.List());

        // The owner can choose the new board at the same address.
        await setup.ConnectAsync();
        Assert.Equal("99", setup.Engine.View().Board!.Serial);
    }

    [Theory(DisplayName = "INV-036, INV-099: A board with another serial number at the same address is left alone")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_board_with_another_serial_number_is_left_alone(bool losesCard)
    {
        await using var setup = await RecordingAsync(isUsb: false);
        setup.Time.Pass(_minute);
        setup.Board.SerialNumber = 99;
        if (losesCard)
        {
            setup.Board.LoseCard();
        }

        await setup.PassAsync(_hour);
        Assert.StartsWith("Another board answers", setup.Engine.View().Problem);
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.CollectNowAsync(default));
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default, isCertain: true));

        Assert.True(setup.Board.Streaming);
        Assert.DoesNotContain(Stop, setup.Board.Commands);
        setup.Board.SerialNumber = 1234;
        await setup.PassAsync(_minute);
        Assert.False(setup.Board.Streaming);
    }

    [Theory(DisplayName = "INV-100: The owner can end a stream that nothing proves to be the recording")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_owner_can_end_a_stream_in_doubt(bool isUsb)
    {
        await using var setup = await RecordingAsync(isUsb);
        setup.Time.Pass(TimeSpan.FromSeconds(20));
        setup.Board.EndRecording();
        setup.Board.StreamTo(0, withCard: false);
        await setup.PassAsync(_minute);
        Assert.True(setup.Engine.View().Current!.IsInDoubt);

        await setup.Engine.StopAsync(default, isCertain: true);

        Assert.False(setup.Board.Streaming);
        Assert.Null(setup.Engine.View().Plan);
        Assert.Null(setup.Engine.View().Current);
    }

    [Theory(DisplayName = "INV-102: The counters of another program say nothing about our file")]
    [InlineData(20, true)]
    [InlineData(20, false)]
    [InlineData(10, true)]
    [InlineData(10, false)]
    public async Task The_counters_of_another_program_say_nothing_about_our_file(int rate, bool stops)
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        await setup.PassAsync(_minute);
        setup.Board.EndRecording();
        await using (var session = await setup.SessionAsync())
        {
            await session.DoAsync("SYST:STR:INT 0", default);
            await session.DoAsync($"SYST:STR:START {rate}", default);
        }

        await setup.PassAsync(3 * _minute);
        Assert.True(setup.Engine.View().Current!.IsInDoubt);
        if (stops)
        {
            await setup.Engine.StopAsync(default, isCertain: true);
        }
        else
        {
            setup.Board.EndRecording();
        }

        await setup.PassAsync(TimeSpan.Zero);

        var ours = Assert.Single(setup.Library.List());
        // Without the owner, the monitor knows that the recording had ended by itself.
        Assert.Equal(stops ? HealthState.Unknown : HealthState.Gaps, ours.Health!.State);
        Assert.DoesNotContain("samples are missing", ours.Health.Text);
    }

    /// <summary>All that another program can do between two looks: where it streams, how fast and how long, and what happens to the card.</summary>
    public static TheoryData<int, int, int, string, bool, bool> OtherStreams()
    {
        var all = new TheoryData<int, int, int, string, bool, bool>();
        foreach (var target in (int[])[0, 1, 2])
        {
            foreach (var error in (string[])(target == 2 ? ["none", "passing", "lost"] : ["none"]))
            {
                foreach (var rate in (int[])[10, 20])
                {
                    foreach (var seconds in (int[])[10, 120])
                    {
                        all.Add(target, rate, seconds, error, target == 1, false);
                        all.Add(target, rate, seconds, error, true, true);
                    }
                }
            }
        }

        return all;
    }

    [Theory(DisplayName = "INV-069, INV-102: What another program does between two looks says nothing about our file or the card")]
    [MemberData(nameof(OtherStreams))]
    public async Task A_stream_between_two_looks_says_nothing_about_our_file(
        int target, int rate, int seconds, string error, bool leavesCardOff, bool hadCardError)
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        if (hadCardError)
        {
            // The board keeps its note about this one until somebody reads it.
            await setup.PassAsync(_minute);
            setup.Board.FailWrite(TimeSpan.FromSeconds(8));
            await setup.StopAsync();
            await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null), default);
        }

        await setup.PassAsync(_minute);
        setup.Time.Pass(_minute / 6);
        setup.Board.EndRecording();
        await using (var session = await setup.SessionAsync())
        {
            await session.DoAsync($"SYST:STOR:SD:ENA {(target == 1 ? 0 : 1)}", default);
            await session.DoAsync($"SYST:STR:INT {target}", default);
            if (target == 2)
            {
                await session.DoAsync("SYST:STOR:SD:FILE \"other.bin\"", default);
            }

            await session.DoAsync($"SYST:STR:START {rate}", default);
            setup.Time.Pass(TimeSpan.FromSeconds(seconds / 2));
            if (error == "passing")
            {
                setup.Board.FailWrite(TimeSpan.FromSeconds(1));
            }
            else if (error == "lost")
            {
                setup.Board.LoseCard();
            }

            setup.Time.Pass(TimeSpan.FromSeconds(seconds / 2));
            // Not by a command: over WiFi, the samples come in front of its answer.
            setup.Board.EndRecording();
            if (leavesCardOff && target != 1)
            {
                await session.DoAsync("SYST:STOR:SD:ENA 0", default);
            }
        }

        await setup.PassAsync(TimeSpan.Zero);

        var ours = setup.Library.List().MaxBy(r => r.Recording, StringComparer.Ordinal)!;
        Assert.Equal(HealthState.Gaps, ours.Health!.State);
        Assert.Contains("stopped by itself", ours.Health.Text);
        Assert.DoesNotContain("samples are missing", ours.Health.Text);
        Assert.DoesNotContain("SD card", ours.Health.Text);
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text.Contains("SD card off") || e.Text.Contains("straight to this computer"));
        Assert.True(setup.Board.Streaming);
        Assert.Equal(2, setup.Board.Interface);
    }

    [Fact(DisplayName = "INV-069: Three early ends in a row with the card off lead around the card, and the page does not claim a reason")]
    public async Task Three_early_ends_in_a_row_with_the_card_off_lead_around_the_card()
    {
        await using var setup = await RecordingAsync(isUsb: false, TestSetup.Plan(collectEvery: null));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(2, setup.Board.Interface);
            setup.Time.Skip(TimeSpan.FromSeconds(10));
            setup.Board.LoseCard();
            setup.Time.Skip(TimeSpan.FromSeconds(10));
            setup.Board.EndRecording();
            await setup.PassAsync(_minute);
        }

        Assert.Equal(1, setup.Board.Interface);
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.Contains("ended early 3 times in a row"));
        Assert.All(setup.Library.List(), r => Assert.DoesNotContain("SD card failed", r.Health!.Text ?? ""));
    }

    [Fact(DisplayName = "INV-100: When the other stream ends, the monitor collects its file and records again")]
    public async Task When_the_other_stream_ends_the_monitor_records_again()
    {
        await using var setup = await RecordingAsync(isUsb: false);
        setup.Time.Pass(_minute);
        setup.Board.EndRecording();
        setup.Board.StreamTo(1, withCard: false);
        await setup.PassAsync(_minute);
        Assert.True(setup.Engine.View().Current!.IsInDoubt);
        Assert.Single(setup.Engine.View().Events, e => e.IsProblem);

        setup.Board.EndRecording();
        await setup.PassAsync(_minute);

        Assert.True(setup.Board.Streaming);
        Assert.Equal(2, setup.Board.Interface);
        Assert.False(setup.Engine.View().Current!.IsInDoubt);
        Assert.Single(setup.Library.List());
    }

    [Theory(DisplayName = "INV-099: After hours without the computer, the monitor still knows its own recording")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task After_hours_the_monitor_still_knows_its_own_recording(bool isUsb, bool losesCard)
    {
        await using var setup = await RecordingAsync(isUsb, TestSetup.Plan(collectEvery: null));
        await setup.PassAsync(_minute);
        setup.Restart();
        setup.Time.Pass(10 * _hour);
        if (losesCard)
        {
            setup.Board.LoseCard();
            setup.Time.Pass(_minute);
        }

        await setup.StopAsync();

        Assert.False(setup.Board.Streaming);
        Assert.Contains(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
        Assert.Single(setup.Library.List());
    }

    [Fact(DisplayName = "INV-099: The monitor ends its own stream to nobody, and starts anew")]
    public async Task The_monitor_ends_its_own_stream_to_nobody()
    {
        await using var setup = new TestSetup(isUsb: true);
        await setup.ConnectAsync();
        var start = setup.Time.GetUtcNow();
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        // The computer lost its power, so nobody stopped the board.
        var saved = File.ReadAllText(setup.StatePath);
        setup.Engine.Dispose();
        await TestSetup.Eventually(() => !setup.Board.Streaming);
        File.WriteAllText(setup.StatePath, saved);
        setup.Board.StreamTo(0, withCard: false, since: start);
        setup.Restart();
        var before = setup.Board.Commands.Count(c => c == Stop);

        await setup.PassAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(before + 1, setup.Board.Commands.Count(c => c == Stop));
        Assert.True(setup.Board.Streaming);
        Assert.NotNull(setup.Engine.View().LiveRows);
    }

    private static async Task AssertLeftAloneAsync(TestSetup setup, int? stopsBefore = null)
    {
        var commands = setup.Board.Commands;
        var stops = stopsBefore ?? commands.Count(c => c == Stop);
        var starts = commands.Count(c => c.StartsWith("SYST:STR:START ", StringComparison.Ordinal));
        var target = setup.Board.Interface;

        await setup.PassAsync(TimeSpan.Zero);
        await setup.PassAsync(_hour);
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.CollectNowAsync(default));
        await Assert.ThrowsAsync<MonitorException>(() => setup.Engine.StopAsync(default));
        await setup.PassAsync(_minute);

        Assert.True(setup.Board.Streaming);
        Assert.Equal(target, setup.Board.Interface);
        Assert.Equal(stops, setup.Board.Commands.Count(c => c == Stop));
        Assert.Equal(starts, setup.Board.Commands.Count(c => c.StartsWith("SYST:STR:START ", StringComparison.Ordinal)));
        Assert.DoesNotContain(setup.Engine.View().Events, e => e.Text == "Recording stopped.");
    }

    private static async Task<TestSetup> RecordingAsync(bool isUsb, RecordingPlan? plan = null)
    {
        var setup = new TestSetup(isUsb: isUsb);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(plan ?? TestSetup.Plan(), default);
        return setup;
    }
}
