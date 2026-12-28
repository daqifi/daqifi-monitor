using System.Globalization;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Tests;

public sealed class RecordingLibraryTests
{
    [Fact]
    public async Task The_table_has_volts_real_times_and_the_inputs_that_were_chosen()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(TimeSpan.FromHours(1));
        using var writer = new StringWriter();

        await setup.Library.WriteCsvAsync(setup.Library.List()[0], writer, default);

        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToArray();
        Assert.Equal("Time,AI0 (V),AI5 (V),DIO", lines[0]);
        Assert.Equal(36_001, lines.Length);
        Assert.StartsWith("2026-12-31T05:00:00", lines[1]);
        Assert.StartsWith("2026-12-31T05:59:59.9", lines[^1]);
        Assert.InRange(double.Parse(lines[1].Split(',')[1], CultureInfo.InvariantCulture), 0.1, 5);
    }

    [Fact]
    public async Task The_picture_has_the_whole_recording()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassAsync(TimeSpan.FromHours(1));

        var preview = await setup.Library.GetPreviewAsync(setup.Library.List()[0], default);

        Assert.Equal(3599.9, preview.Seconds, 3);
        Assert.Equal(["AI0", "AI5"], preview.Series.Select(s => s.Name));
        Assert.Equal("V", preview.Unit);
        Assert.All(preview.Series, s => Assert.All(s.Low.Zip(s.High), v => Assert.True(v.First <= v.Second)));
    }

    [Theory]
    [InlineData("DAQiFi/log_1.bin", "log_1.bin")]
    [InlineData("/DAQiFi/P001/log_1.bin", "P001_log_1.bin")]
    [InlineData("DAQiFi/../../.ssh/x", "_.._.ssh_x")]
    public void A_name_from_the_card_stays_in_the_folder(string cardPath, string expected) =>
        Assert.Equal(expected, RecordingLibrary.LocalName(cardPath));

    [Fact]
    public async Task A_name_from_the_web_stays_in_the_folder()
    {
        await using var setup = new TestSetup();

        Assert.Null(setup.Library.Find("../monitor.json"));
        Assert.Null(setup.Library.Find(".."));
    }
}
