using System.Globalization;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;

namespace Daqifi.Monitor.Tests;

/// <summary>Boards that are not a Nyquist 1. They say themselves what they have, and the monitor has no list of them.</summary>
public sealed class OtherBoardsTests
{
    /// <summary>As many inputs as a board can have. Its last input has the highest bit.</summary>
    public static SimulatedModel Many { get; } = new("Rig32", 32, 32, -10, 10, 1 << 23, 20);

    private static readonly Dictionary<string, SimulatedModel> _models = new()
    {
        ["Nq3"] = new("Nq3", 8, 16, -10, 10, 1 << 18, 20),
        ["Rig3"] = new("Rig3", 3, 2, -2.5, 2.5, 1 << 16, 5),
        ["Rig24"] = new("Rig24", 24, 4, 0, 50, 1 << 16, 50),
        ["RigMilli"] = new("RigMilli", 4, 0, -0.05, 0.05, 1 << 23, 0.1f),
        ["Rig32"] = Many,
    };

    /// <summary>Another voltage on each input, over the whole range of the board.</summary>
    public static double VoltsOn(SimulatedModel model, int input) =>
        model.Lowest + ((model.Highest - model.Lowest) * (0.05 + (0.9 * input / (model.Analog - 1))));

    private static async Task<TestSetup> ReadyAsync(string name)
    {
        var model = _models[name];
        var setup = new TestSetup(model: model);
        setup.Board.Volts = (input, _) => VoltsOn(model, input);
        await setup.ConnectAsync();
        return setup;
    }

    [Theory(DisplayName = "INV-198: A recording of a board that is not a Nyquist 1 has all its inputs with their own voltages")]
    [InlineData("Nq3", false)]
    [InlineData("Nq3", true)]
    [InlineData("Rig3", false)]
    [InlineData("Rig3", true)]
    [InlineData("Rig24", false)]
    [InlineData("Rig24", true)]
    [InlineData("RigMilli", false)]
    [InlineData("RigMilli", true)]
    [InlineData("Rig32", false)]
    [InlineData("Rig32", true)]
    public async Task A_recording_has_all_inputs_with_their_own_voltages(string name, bool withoutCard)
    {
        var model = _models[name];
        await using var setup = await ReadyAsync(name);
        Assert.Equal(model.Analog, setup.Engine.View().Board!.AnalogChannels);

        // Without AI0 and AI1, so that an input that is taken for another one is noticed.
        int[] inputs = [.. Enumerable.Range(2, model.Analog - 2)];
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { Channels = inputs, Digital = true, WithoutCard = withoutCard }, default);
        await setup.PassMinutesAsync(1);
        if (withoutCard)
        {
            await TestSetup.Eventually(() => setup.Engine.View().Values is not null);
            var now = setup.Engine.View().Values!;
            Assert.Equal(inputs, now.Volts.Keys.Order());
            Assert.Equal(model.Digital, now.Digital.Count);
            Assert.All(now.Volts, v => Assert.Equal(VoltsOn(model, v.Key), v.Value, model.Range / 10_000));
        }

        await setup.Engine.StopAsync(default);
        await setup.PassMinutesAsync(3);

        var recording = Assert.Single(setup.Library.List());
        using var csv = new StringWriter();
        await setup.Library.WriteCsvAsync(recording, csv, default);
        var lines = csv.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var titles = lines[0].Trim().Split(',');
        Assert.Equal(inputs.Select(i => $"AI{i} (V)"), titles.Where(t => t.StartsWith("AI", StringComparison.Ordinal)));
        if (model.Digital > 0)
        {
            // One number for all of them, with a bit for each. The first and the last one change.
            var digital = Array.FindIndex(titles, t => t.StartsWith('D'));
            var last = model.Digital > 16 ? 1u << (model.Digital - 1) : 0;
            Assert.Equal<uint>([0, 1 | last], lines.Skip(1).Select(l => uint.Parse(l.Trim().Split(',')[digital], CultureInfo.InvariantCulture)).Distinct().Order().ToArray());
        }

        var values = lines[^1].Trim().Split(',').Skip(1).Take(inputs.Length).Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToList();
        Assert.All(inputs.Zip(values), v => Assert.Equal(VoltsOn(model, v.First), v.Second, model.Range / 10_000));

        var summary = await RecordingSummary.ReadAsync(setup.Library, new ReportScope(null), default);
        Assert.Equal(inputs, summary.Channels.Select(c => c.Input));
        Assert.All(summary.Channels, c => Assert.Equal(VoltsOn(model, c.Input), c.Mean!.Value, model.Range / 10_000));
        Assert.NotEmpty(RecordingReport.Write(summary, setup.Time.LocalTimeZone, setup.Time.GetUtcNow()));
    }

    [Theory(DisplayName = "INV-198: A board can have 32 inputs of each kind, and no address has a board that says more")]
    [InlineData(32, 32, true)]
    [InlineData(33, 32, false)]
    [InlineData(32, 33, false)]
    public async Task A_board_can_have_32_inputs_of_each_kind(int analog, int digital, bool isTaken)
    {
        await using var setup = new TestSetup(model: Many with { Analog = analog, Digital = digital });

        if (isTaken)
        {
            await setup.ConnectAsync();
            Assert.Equal(analog, setup.Engine.View().Board!.AnalogChannels);
        }
        else
        {
            var refusal = await Assert.ThrowsAnyAsync<Exception>(setup.ConnectAsync);
            Assert.Contains("32", refusal.Message);
            Assert.Null(setup.Engine.View().Board);
        }
    }

    [Fact(DisplayName = "INV-198: The page counts the bytes of a value by the resolution of the board")]
    public async Task The_page_counts_the_bytes_of_a_value()
    {
        foreach (var (name, bytes) in new[] { ("Nq1", 2), ("Rig3", 3), ("Nq3", 3), ("Rig32", 4) })
        {
            await using var setup = new TestSetup(model: name == "Nq1" ? null : _models[name]);
            await setup.ConnectAsync();
            Assert.Equal(bytes, setup.Engine.View().Board!.BytesPerValue);
        }
    }

    [Theory(DisplayName = "INV-198, INV-193: The check shows all inputs of a board that is not a Nyquist 1")]
    [InlineData("Nq3")]
    [InlineData("Rig3")]
    [InlineData("Rig24")]
    [InlineData("RigMilli")]
    [InlineData("Rig32")]
    public async Task The_check_shows_all_inputs(string name)
    {
        var model = _models[name];
        await using var setup = await ReadyAsync(name);
        setup.Board.InputsOn = 1;
        using var page = new CancellationTokenSource();
        IReadOnlyList<InputReading> shown = [];

        await setup.Engine.CheckInputsAsync(
            readings =>
            {
                shown = readings;
                return page.CancelAsync();
            },
            page.Token);

        Assert.Equal(Enumerable.Range(0, model.Analog), shown.Select(r => r.Input));
        Assert.All(shown, r => Assert.Equal(VoltsOn(model, r.Input), r.Volts!.Value, 0.001));
        Assert.Equal(1u, setup.Board.InputsOn);
    }
}
