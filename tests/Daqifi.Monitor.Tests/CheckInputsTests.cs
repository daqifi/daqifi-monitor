using System.Threading.Channels;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Tests;

public sealed class CheckInputsTests
{
    private const uint AllInputs = 0xFFFF;

    /// <summary>A page that shows the readings until it is closed.</summary>
    private sealed class OpenCheck : IAsyncDisposable
    {
        private readonly Channel<IReadOnlyList<InputReading>> _readings = Channel.CreateUnbounded<IReadOnlyList<InputReading>>();
        private readonly CancellationTokenSource _page = new();

        public OpenCheck(MonitorEngine engine) => Ended = engine.CheckInputsAsync(r => _readings.Writer.WriteAsync(r).AsTask(), _page.Token);

        /// <summary>Ends with the reason.</summary>
        public Task<string> Ended { get; }

        /// <summary>The next reading, or the failure of the check.</summary>
        public async Task<IReadOnlyList<InputReading>> NextAsync()
        {
            var next = _readings.Reader.ReadAsync().AsTask();
            if (await Task.WhenAny(next, Ended).WaitAsync(TimeSpan.FromSeconds(30)) == Ended && !next.IsCompleted)
            {
                Assert.Fail("The check ended: " + await Ended);
            }

            return await next;
        }

        /// <summary>A reading that began after this moment.</summary>
        public async Task<IReadOnlyList<InputReading>> NewAsync()
        {
            while (_readings.Reader.TryRead(out _))
            {
            }

            await NextAsync();
            return await NextAsync();
        }

        /// <summary>How many readings came that nobody has taken.</summary>
        public int Left => _readings.Reader.Count;

        public Task CloseAsync() => _page.CancelAsync();

        public async ValueTask DisposeAsync()
        {
            await CloseAsync();
            await Ended.ContinueWith(_ => { }, TaskScheduler.Default);
            _page.Dispose();
        }
    }

    private static async Task<TestSetup> ReadyAsync(bool isUsb = false, int most = 100_000)
    {
        var setup = new TestSetup(isUsb: isUsb) { CheckMost = most };
        setup.Restart();
        await setup.ConnectAsync();
        return setup;
    }

    [Fact(DisplayName = "INV-190, INV-191: The inputs of a ready board are shown, and the board is left as it was")]
    public async Task The_inputs_of_a_ready_board_are_shown()
    {
        await using var setup = await ReadyAsync();
        var (files, before) = (setup.Board.Files.Count, setup.Board.InputsOn);
        await using var check = new OpenCheck(setup.Engine);

        var inputs = await check.NextAsync();

        Assert.Equal(Enumerable.Range(0, 16), inputs.Select(i => i.Input));
        Assert.All(inputs, i => Assert.InRange(i.Volts!.Value, 0, 5));
        Assert.Contains(inputs, i => i.Volts > 0);
        Assert.Equal(AllInputs, setup.Board.InputsOn);
        Assert.False(setup.Board.Streaming);

        await check.CloseAsync();
        await check.Ended;
        Assert.NotEqual(AllInputs, before);
        Assert.Equal(before, setup.Board.InputsOn);
        Assert.Equal(files, setup.Board.Files.Count);
        Assert.False(setup.Board.IsInStandby);
        Assert.Null(setup.Engine.View().Problem);
    }

    [Fact(DisplayName = "INV-191: What the board measures of itself stays on during the check")]
    public async Task What_the_board_measures_of_itself_stays_on()
    {
        const uint Battery = 1u << 20;
        await using var setup = await ReadyAsync();
        setup.Board.InputsOn = Battery;
        await using var check = new OpenCheck(setup.Engine);

        await check.NextAsync();
        Assert.Equal(AllInputs | Battery, setup.Board.InputsOn);

        await check.CloseAsync();
        await check.Ended;
        Assert.Equal(Battery, setup.Board.InputsOn);
    }

    [Fact(DisplayName = "INV-191, INV-192: A board that refuses the question ends the check, and is left as it was")]
    public async Task A_board_that_refuses_the_question_is_left_as_it_was()
    {
        await using var setup = await ReadyAsync(isUsb: true);
        setup.Board.LosePower();
        await using var check = new OpenCheck(setup.Engine);
        await check.NextAsync();

        setup.Board.RefusesVoltages = true;

        Assert.Contains("no more", await check.Ended);
        Assert.Equal(0u, setup.Board.InputsOn);
        Assert.True(setup.Board.IsInStandby);
    }

    [Fact(DisplayName = "INV-191: A board in standby is switched on for the check, and goes back into standby")]
    public async Task A_board_in_standby_goes_back_into_standby()
    {
        await using var setup = await ReadyAsync(isUsb: true);
        setup.Board.LosePower();
        Assert.True(setup.Board.IsInStandby);
        await using var check = new OpenCheck(setup.Engine);

        Assert.All(await check.NextAsync(), i => Assert.NotNull(i.Volts));
        Assert.False(setup.Board.IsInStandby);

        await check.CloseAsync();
        await check.Ended;
        Assert.True(setup.Board.IsInStandby);
        Assert.Equal(0u, setup.Board.InputsOn);
    }

    [Fact(DisplayName = "INV-190: A board that records is not asked")]
    public async Task A_board_that_records_is_not_asked()
    {
        await using var setup = await ReadyAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        var refusal = await Assert.ThrowsAsync<MonitorException>(() => new OpenCheck(setup.Engine).Ended);

        Assert.Contains("does not record", refusal.Message);
        Assert.True(setup.Board.Streaming);
    }

    [Fact(DisplayName = "INV-190: A board that another program uses is not asked")]
    public async Task A_board_that_another_program_uses_is_not_asked()
    {
        await using var setup = await ReadyAsync();
        var before = setup.Board.InputsOn;
        setup.Board.StreamTo(0, withCard: false);

        var refusal = await Assert.ThrowsAsync<MonitorException>(() => new OpenCheck(setup.Engine).Ended);

        Assert.Contains("Another program", refusal.Message);
        Assert.True(setup.Board.Streaming);
        Assert.Equal(before, setup.Board.InputsOn);
    }

    [Fact(DisplayName = "INV-191, INV-192: When another program starts a stream, the check ends and changes nothing more")]
    public async Task When_another_program_starts_a_stream_the_check_ends()
    {
        await using var setup = await ReadyAsync(isUsb: true);
        setup.Board.LosePower();
        await using var check = new OpenCheck(setup.Engine);
        await check.NextAsync();

        setup.Board.StreamTo(1, withCard: false);

        Assert.Contains("another program", await check.Ended);
        Assert.True(setup.Board.Streaming);
        Assert.False(setup.Board.IsInStandby);
        Assert.Equal(AllInputs, setup.Board.InputsOn);
        Assert.Null(setup.Engine.View().Problem);
    }

    [Theory(DisplayName = "INV-191: When another program has chosen other inputs, the check leaves them and the power alone")]
    [InlineData(0)]
    [InlineData(AllInputs)]
    public async Task When_another_program_has_chosen_other_inputs_nothing_is_put_back(uint before)
    {
        await using var setup = await ReadyAsync(isUsb: true);
        setup.Board.LosePower();
        setup.Board.InputsOn = before;
        await using var check = new OpenCheck(setup.Engine);
        await check.NextAsync();

        setup.Board.InputsOn = 1;
        await check.CloseAsync();
        await check.Ended;

        Assert.Equal(1u, setup.Board.InputsOn);
        Assert.False(setup.Board.IsInStandby);
    }

    [Fact(DisplayName = "INV-192: A recording starts during a check, with its own inputs")]
    public async Task A_recording_starts_during_a_check()
    {
        await using var setup = await ReadyAsync();
        await using var check = new OpenCheck(setup.Engine);
        await check.NextAsync();

        await setup.Engine.StartAsync(TestSetup.Plan(), default);

        Assert.Contains("something else", await check.Ended);
        Assert.True(setup.Board.Streaming);
        Assert.Equal(0b100001u, setup.Board.InputsOn);
    }

    [Fact(DisplayName = "INV-192: A second check ends the first one")]
    public async Task A_second_check_ends_the_first_one()
    {
        await using var setup = await ReadyAsync();
        var before = setup.Board.InputsOn;
        await using var first = new OpenCheck(setup.Engine);
        await first.NextAsync();
        await using var second = new OpenCheck(setup.Engine);

        await second.NextAsync();

        Assert.Contains("something else", await first.Ended);
        await second.CloseAsync();
        await second.Ended;
        Assert.Equal(before, setup.Board.InputsOn);
    }

    [Fact(DisplayName = "INV-192: A forgotten check ends by itself")]
    public async Task A_forgotten_check_ends_by_itself()
    {
        await using var setup = await ReadyAsync(most: 3);
        var before = setup.Board.InputsOn;
        await using var check = new OpenCheck(setup.Engine);

        Assert.Contains("ended by itself", await check.Ended.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(before, setup.Board.InputsOn);
    }

    [Fact(DisplayName = "INV-192: A closed page ends the check at once, and not after many more questions")]
    public async Task A_closed_page_ends_the_check_at_once()
    {
        await using var setup = await ReadyAsync(most: 300);
        await using var check = new OpenCheck(setup.Engine);
        await check.NextAsync();
        await check.CloseAsync();

        await check.Ended;

        // The check can be in the middle of a reading when the page closes.
        Assert.InRange(check.Left, 0, 20);
    }

    [Fact(DisplayName = "INV-192: A connection that breaks ends the check, and the owner hears it")]
    public async Task A_connection_that_breaks_ends_the_check()
    {
        await using var setup = await ReadyAsync();
        await using var check = new OpenCheck(setup.Engine);
        await check.NextAsync();

        setup.Board.CutConnection();

        await Assert.ThrowsAsync<MonitorException>(() => check.Ended);
    }

    [Fact(DisplayName = "INV-193: The value of the sensor is beside the volts, and follows a change of the sensor")]
    public async Task The_value_of_the_sensor_is_beside_the_volts()
    {
        await using var setup = await ReadyAsync();
        setup.Engine.SetSensor(SensorTests.Oven());
        await using var check = new OpenCheck(setup.Engine);

        var inputs = await check.NextAsync();

        Assert.Equal(("Oven 2", "°C"), (inputs[5].Name, inputs[5].Unit));
        Assert.Equal((inputs[5].Volts!.Value - 1) * 50, inputs[5].Value!.Value, 9);
        Assert.Null(inputs[4].Name);
        Assert.Null(inputs[4].Value);

        setup.Engine.SetSensor(SensorTests.Oven(top: 400));
        inputs = await check.NewAsync();
        Assert.Equal((inputs[5].Volts!.Value - 1) * 100, inputs[5].Value!.Value, 9);
    }

    [Fact(DisplayName = "INV-193: The value of a sensor allows for the load of the input")]
    public async Task The_value_of_a_sensor_allows_for_the_load_of_the_input()
    {
        await using var setup = await ReadyAsync();
        var level = new Sensor { Input = 5, Name = "Level", Unit = "bar", Kind = SensorKind.CurrentLoop, Resistor = 250, ValueAt4 = 0, ValueAt20 = 10 };
        setup.Engine.SetSensor(level);
        await using var check = new OpenCheck(setup.Engine);

        var input = (await check.NextAsync())[5];

        // 20 kΩ beside 250 Ω
        Assert.Equal((level with { InputLoad = 20_000 }).ToValue(input.Volts!.Value), input.Value);
        Assert.NotEqual(level.ToValue(input.Volts!.Value), input.Value);
    }

    [Fact(DisplayName = "INV-193: An input that the board has not measured has no value")]
    public async Task An_input_without_a_value_is_not_0_volts()
    {
        await using var setup = await ReadyAsync();
        setup.Engine.SetSensor(SensorTests.Oven());
        setup.Board.InputWithoutValue = 5;
        await using var check = new OpenCheck(setup.Engine);

        var inputs = await check.NextAsync();

        Assert.Null(inputs[5].Volts);
        Assert.Null(inputs[5].Value);
        Assert.NotNull(inputs[4].Volts);
    }

    [Fact(DisplayName = "INV-193: An input that another program switches off during the check has no value")]
    public async Task An_input_that_was_switched_off_is_not_0_volts()
    {
        await using var setup = await ReadyAsync();
        await using var check = new OpenCheck(setup.Engine);
        await check.NextAsync();

        setup.Board.InputsOn = 1;
        var inputs = await check.NewAsync();

        Assert.NotNull(inputs[0].Volts);
        Assert.All(inputs.Skip(1), i => Assert.Null(i.Volts));
    }

    [Fact(DisplayName = "INV-193: A board that gives whole millivolts shows the same volts")]
    public async Task A_board_that_gives_millivolts_shows_the_same_volts()
    {
        await using var setup = await ReadyAsync();
        setup.Board.GivesMillivolts = true;
        await using var check = new OpenCheck(setup.Engine);

        Assert.All(await check.NextAsync(), i => Assert.InRange(i.Volts!.Value, 0, 5));
    }
}
