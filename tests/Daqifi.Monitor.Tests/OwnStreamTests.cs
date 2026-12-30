using Daqifi.Monitor.Boards;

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
            await Assert.ThrowsAnyAsync<Exception>(() => reading);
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
