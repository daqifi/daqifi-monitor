using System.Globalization;
using Daqifi.Core.Communication.Messages;
using Daqifi.Monitor.Recordings;
using Google.Protobuf;

namespace Daqifi.Monitor.Tests;

public sealed class SensorTests
{
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    internal static Sensor Oven(int input = 5, double top = 200) => new()
    {
        Input = input, Name = "Oven 2", Unit = "°C", Kind = SensorKind.TwoPoints, VoltsA = 1, ValueA = 0, VoltsB = 5, ValueB = top,
        CalibratedOn = new DateOnly(2026, 12, 1),
    };

    private static Sensor Thermistor(string kind, double? load = null, string unit = "°C") => new()
    {
        Input = 0, Name = "Water", Unit = unit, Kind = kind, R25 = 10_000, Beta = 3950, Resistor = 10_000, Supply = 3.3, InputLoad = load,
    };

    [Fact(DisplayName = "INV-160: Each kind of sensor gives the value of its circuit")]
    public void Each_kind_of_sensor_gives_the_value_of_its_circuit()
    {
        Assert.Equal(75, Oven().ToValue(2.5)!.Value, 9);
        Assert.Equal(-50, Oven().ToValue(0)!.Value, 9);

        var loop = new Sensor { Input = 0, Name = "Level", Unit = "bar", Kind = SensorKind.CurrentLoop, Resistor = 250, ValueAt4 = 0, ValueAt20 = 10 };
        Assert.Equal(5, loop.ToValue(3)!.Value, 9);
        // 20 kΩ beside 250 Ω: 12 mA gives less than 3 V, and the value stays right.
        Assert.Equal(5, (loop with { InputLoad = 20_000 }).ToValue(0.012 / ((1 / 250.0) + (1 / 20_000.0)))!.Value, 9);

        // The voltages are those of the circuit, calculated by hand: 10 kΩ at 25 °C, and 3,588.2 Ω at 50 °C.
        Assert.Equal(25, Thermistor(SensorKind.ThermistorToGround).ToValue(1.65)!.Value, 6);
        Assert.Equal(50, Thermistor(SensorKind.ThermistorToGround).ToValue(3.3 * 3588.2 / 13588.2)!.Value, 2);
        Assert.Equal(25, Thermistor(SensorKind.ThermistorToGround, 20_000).ToValue(1.32)!.Value, 6);
        Assert.Equal(25, Thermistor(SensorKind.ThermistorToSupply, 20_000).ToValue(1.32)!.Value, 6);
        Assert.Equal(50, Thermistor(SensorKind.ThermistorToSupply).ToValue(3.3 * 10000 / 13588.2)!.Value, 2);
        Assert.Equal(77, Thermistor(SensorKind.ThermistorToGround, unit: "°F").ToValue(1.65)!.Value, 6);
    }

    [Theory(DisplayName = "INV-159: A voltage that a sensor can't give has no value")]
    [InlineData(SensorKind.ThermistorToGround, 3.3)]
    [InlineData(SensorKind.ThermistorToGround, 4)]
    [InlineData(SensorKind.ThermistorToGround, 0)]
    [InlineData(SensorKind.ThermistorToGround, -0.01)]
    [InlineData(SensorKind.ThermistorToSupply, 0)]
    [InlineData(SensorKind.ThermistorToSupply, 3.3)]
    [InlineData(SensorKind.ThermistorToSupply, -0.01)]
    [InlineData("a kind of a newer version", 1)]
    [InlineData(SensorKind.Voltage, double.NaN)]
    public void A_voltage_that_a_sensor_can_not_give_has_no_value(string kind, double volts) => Assert.Null(Thermistor(kind).ToValue(volts));

    [Fact(DisplayName = "INV-154: A sensor that the disk does not take is not set up, and the owner hears it")]
    public async Task A_sensor_that_the_disk_does_not_take_is_not_set_up()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        Directory.CreateDirectory(setup.StatePath + ".new");

        Assert.Contains("can't save this", Assert.Throws<MonitorException>(() => setup.Engine.SetSensor(Oven(3) with { Name = "Other" })).Message);
        Assert.Contains("can't save this", Assert.Throws<MonitorException>(() => setup.Engine.RemoveSensor(Oven().Input)).Message);

        Assert.Equal(Oven().Input, Assert.Single(setup.Engine.View().Sensors).Input);
        Directory.Delete(setup.StatePath + ".new");
    }

    [Fact(DisplayName = "INV-176: A sensor that another page set up in the meantime is not replaced")]
    public async Task A_sensor_that_another_page_set_up_is_not_replaced()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        var valve = Oven() with { Name = "Valve" };
        void Save(Sensor sensor, Sensor? before) => setup.Engine.SetSensor(sensor, now => now == before);
        Save(Oven(), null);

        Assert.Equal(Oven(), Assert.Throws<SensorChangedException>(() => Save(valve, null)).Now);
        Assert.Throws<SensorChangedException>(() => Save(valve, Oven(top: 400)));
        Assert.Equal("Oven 2", Assert.Single(setup.Engine.View().Sensors).Name);

        Save(valve, Oven());
        setup.Engine.RemoveSensor(valve.Input);
        Assert.Null(Assert.Throws<SensorChangedException>(() => Save(Oven(), valve)).Now);
        Assert.Empty(setup.Engine.View().Sensors);
    }

    [Fact(DisplayName = "INV-158: A setup that has no answer is refused, and changes nothing")]
    public async Task A_setup_that_has_no_answer_is_refused()
    {
        await using var setup = new TestSetup();
        Assert.Throws<MonitorException>(() => setup.Engine.SetSensor(Oven()));
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven(3));
        foreach (var (wrong, reason) in new (Sensor, string)[]
                 {
                     (Oven(4), "AI3 has this name"), (Oven(4) with { Name = "OVEN 2" }, "AI3 has this name"),
                     (Oven(16), "AI0 to AI15"), (Oven(-1), "AI0 to AI15"),
                     (Oven() with { Name = " " }, "name of 40"), (Oven() with { Name = null! }, "name of 40"), (Oven() with { Name = new string('a', 41) }, "name of 40"),
                     (Oven() with { Name = "a\nb" }, "name of 40"), (Oven() with { Name = "=1+1" }, "Begin the name"), (Oven() with { Name = "ai7" }, "that of an input"),
                     (Oven() with { Unit = "" }, "Give a unit"), (Oven() with { Kind = "other" }, "does not know"),
                     (Oven() with { VoltsB = 1 }, "voltages must be different"), (Oven() with { ValueB = 0 }, "values must be different"), (Oven() with { ValueA = null }, "Give two voltages"),
                     (new Sensor { Input = 1, Name = "x", Unit = "A" }, "the unit is V"),
                     (new Sensor { Input = 1, Name = "x", Unit = "bar", Kind = SensorKind.CurrentLoop, Resistor = 0, ValueAt4 = 0, ValueAt20 = 1 }, "more than 0"),
                     (Thermistor(SensorKind.ThermistorToGround) with { Unit = "bar" }, "°C or °F"),
                     (Thermistor(SensorKind.ThermistorToSupply) with { Beta = -1 }, "more than 0"),
                 })
        {
            Assert.Contains(reason, Assert.Throws<MonitorException>(() => setup.Engine.SetSensor(wrong)).Message);
        }

        Assert.Equal(Oven(3), Assert.Single(setup.Engine.View().Sensors));
        setup.Restart();
        Assert.Equal(Oven(3), Assert.Single(setup.Engine.View().Sensors));
    }

    [Theory(DisplayName = "INV-157: A file keeps the sensors of its start, and a change counts from the next one")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_keeps_the_sensors_of_its_start(bool withoutCard)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetSensor(Oven(9) with { Name = "Not recorded" });
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);

        setup.Engine.SetSensor(Oven(top: 400));
        Assert.EndsWith("That counts from the next file.", setup.Engine.View().Events[0].Text);
        setup.Restart();
        await setup.PassMinutesAsync(61);
        setup.Engine.RemoveSensor(5);
        await setup.StopAsync();

        var files = setup.Library.List().OrderBy(f => f.StartedAt).ToList();
        // A restart of the monitor ends a live file too.
        Assert.Equal(withoutCard ? 3 : 2, files.Count);
        Assert.Equal(Oven() with { InputLoad = 20_000 }, Assert.Single(files[0].Sensors));
        Assert.All(files.Skip(1), f => Assert.Equal(400, Assert.Single(f.Sensors).ValueB));
        Assert.Equal(["Not recorded"], setup.Engine.View().Sensors.Select(s => s.Name));
    }

    [Fact(DisplayName = "INV-156, INV-160: The table has the volts and after them the value with its name and unit")]
    public async Task The_table_has_the_volts_and_the_value()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven() with { Name = "Oven 2, \"left\"" });
        setup.Engine.SetSensor(new Sensor { Input = 0, Name = "Supply", Unit = "V" });
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(_hour);
        using var writer = new StringWriter();

        await setup.Library.WriteCsvAsync(setup.Library.List()[0], writer, default);

        // The mark at the start tells Excel how to read the degree sign.
        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToArray();
        Assert.Equal("\uFEFFTime,AI0 (V),Supply (V),AI5 (V),\"Oven 2, \"\"left\"\" (°C)\",DIO", lines[0]);
        Assert.Equal(36_001, lines.Length);
        Assert.All(lines.Skip(1).Take(100), line =>
        {
            var cells = line.Split(',').Skip(1).Take(4).Select(c => double.Parse(c, CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal(cells[0], cells[1]);
            Assert.Equal((cells[2] - 1) * 50, cells[3], 0.001);
        });
    }

    [Fact(DisplayName = "INV-156, INV-159: A broken wire leaves a gap in the chart and an empty cell, and the volts stay")]
    public async Task A_broken_wire_leaves_a_gap()
    {
        await using var setup = new TestSetup();
        using var file = new MemoryStream();
        new DaqifiOutMessage { TimestampFreq = 1000, AnalogInPortNum = 16, AnalogInRes = 4096 }.WriteDelimitedTo(file);
        for (uint row = 0; row < 600; row++)
        {
            // Without a wire, the input is at the supply.
            new DaqifiOutMessage { MsgTimeStamp = row + 1, AnalogInData = { row < 300 ? 1000 : 4095 } }.WriteDelimitedTo(file);
        }

        setup.Board.AddFile("DAQiFi/wire.bin", file.ToArray());
        await setup.ConnectAsync();
        await setup.Engine.ListCardAsync(default);
        await setup.Engine.FetchAsync("DAQiFi/wire.bin", default);
        var recording = setup.Library.List()[0] with { Sensors = [Thermistor(SensorKind.ThermistorToGround)] };

        var series = Assert.Single((await setup.Library.GetPreviewAsync(recording, default)).Series);
        using var writer = new StringWriter();
        await setup.Library.WriteCsvAsync(recording, writer, default);

        Assert.Equal(("Water", "°C"), (series.Name, series.Unit));
        Assert.StartsWith("AI0: NTC thermistor to GND", series.Note);
        Assert.NotNull(series.Low[0]);
        Assert.All(series.Low.Zip(series.High).Take(149), v => Assert.Equal(v.First!.Value, v.Second!.Value, 9));
        Assert.Null(series.Low[^1]);
        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split(',')).ToArray();
        Assert.Equal(601, lines.Length);
        Assert.NotEqual("", lines[1][2]);
        Assert.NotEqual("", lines[^1][1]);
        Assert.Equal("", lines[^1][2]);
    }

    [Fact(DisplayName = "INV-157: At another board the sensors stay, and the owner is told to check them")]
    public async Task At_another_board_the_sensors_stay()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        await using var other = new Simulation.SimulatedBoard { SerialNumber = 99 };

        await setup.Engine.ConnectAsync("127.0.0.1", other.Port, default);

        Assert.Single(setup.Engine.View().Sensors);
        Assert.Contains(setup.Engine.View().Events, e => e.Text.StartsWith("This is another board", StringComparison.Ordinal));
    }
}
