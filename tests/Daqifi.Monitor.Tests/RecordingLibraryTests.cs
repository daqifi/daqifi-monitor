using System.Globalization;
using Daqifi.Core.Communication.Messages;
using Daqifi.Monitor.Recordings;
using Google.Protobuf;

namespace Daqifi.Monitor.Tests;

public sealed class RecordingLibraryTests
{
    [Fact(DisplayName = "INV-026, INV-027, INV-028: The table has volts real times and the inputs that were chosen")]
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

    [Theory(DisplayName = "INV-030: A name from the card stays in the folder")]
    [InlineData("DAQiFi/log_1.bin", "log_1.bin")]
    [InlineData("/DAQiFi/P001/log_1.bin", "P001_log_1.bin")]
    [InlineData("DAQiFi/../../.ssh/x", "_.._.ssh_x")]
    public void A_name_from_the_card_stays_in_the_folder(string cardPath, string expected) =>
        Assert.Equal(expected, RecordingLibrary.LocalName(cardPath));

    [Fact(DisplayName = "INV-030: A name from the web stays in the folder")]
    public async Task A_name_from_the_web_stays_in_the_folder()
    {
        await using var setup = new TestSetup();

        Assert.Null(setup.Library.Find("../monitor.json"));
        Assert.Null(setup.Library.Find(".."));
    }

    [Fact(DisplayName = "INV-029: One sample that is a peak is in the chart of a long recording")]
    public async Task One_sample_that_is_a_peak_is_in_the_chart_of_a_long_recording()
    {
        await using var setup = new TestSetup();
        using var file = new MemoryStream();
        new DaqifiOutMessage { TimestampFreq = 1000, AnalogInPortNum = 16, AnalogInRes = 4096 }.WriteDelimitedTo(file);
        for (uint row = 0; row < 20_000; row++)
        {
            new DaqifiOutMessage { MsgTimeStamp = row + 1, AnalogInData = { row == 7777 ? 4000 : 100 } }.WriteDelimitedTo(file);
        }

        setup.Board.AddFile("DAQiFi/peak.bin", file.ToArray());
        await setup.ConnectAsync();
        await setup.Engine.ListCardAsync(default);
        await setup.Engine.FetchAsync("DAQiFi/peak.bin", default);

        var info = setup.Library.List()[0];
        var preview = await setup.Library.GetPreviewAsync(info, default);
        using var table = new StringWriter();
        await setup.Library.WriteCsvAsync(info, table, default);

        Assert.Single(preview.Series[0].High, v => v > 4.8);
        // The file has no date, so the table has none either (INV-027).
        Assert.StartsWith("Relative Time (s)", table.ToString());
    }

    [Fact(DisplayName = "INV-097: Two recordings that arrive at once under one name never mix")]
    public async Task Two_recordings_that_arrive_at_once_under_one_name_never_mix()
    {
        await using var setup = new TestSetup();
        var library = setup.Library;
        byte[][] files = [[1, 1], [2, 2]];

        for (var round = 0; round < 200; round++)
        {
            using var together = new Barrier(files.Length);
            await Task.WhenAll(files.Select(bytes => Task.Run(async () =>
            {
                var info = new RecordingInfo { Name = "same.bin", CardPath = "same.bin", Size = bytes.Length, Crc32 = CrcOf(bytes) };
                together.SignalAndWait();
                await library.ReceiveAsync(info, new MemoryStream(bytes), default);
                // The report of the other monitor also writes the info, with the mark of a file that may be gone.
                library.TakeHealth(info.Name, info.Size, info.Crc32, new RecordingHealth(HealthState.Complete));
            })));

            Assert.Equal(CrcOf(await File.ReadAllBytesAsync(library.PathOf("same.bin"))), library.Find("same.bin")!.Crc32);
        }

        Assert.DoesNotContain(Directory.EnumerateFiles(library.Folder), f => f.EndsWith(".part", StringComparison.Ordinal) || f.EndsWith(".new", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-152: The list has each change, and reads only what changed")]
    public async Task The_list_has_each_change_and_reads_only_what_changed()
    {
        await using var setup = new TestSetup();
        var library = setup.Library;
        var writes = 0;
        await AddAsync("a.bin", 1);
        await AddAsync("b.bin", 2);
        var first = library.Look();
        Assert.Equal(["b.bin", "a.bin"], first.Recordings.Select(r => r.Name));
        Assert.Equal(first.Mark, library.Look().Mark);

        await AddAsync("c.bin", 3);
        var second = library.Look();
        Assert.Equal(["c.bin", "b.bin", "a.bin"], second.Recordings.Select(r => r.Name));
        Assert.Same(first.Recordings[1], second.Recordings[2]);
        Assert.NotEqual(first.Mark, second.Mark);

        library.TakeHealth("a.bin", 1, CrcOf([1]), new RecordingHealth(HealthState.Gaps, "12 samples are missing."));
        Age("a.bin");
        var third = library.Look();
        Assert.Equal("12 samples are missing.", third.Recordings[2].Health!.Text);

        // As many bytes as before.
        library.TakeHealth("a.bin", 1, CrcOf([1]), new RecordingHealth(HealthState.Gaps, "13 samples are missing."));
        Assert.Equal("13 samples are missing.", library.Look().Recordings[2].Health!.Text);
        Assert.NotEqual(third.Mark, library.Look().Mark);

        // Another program holds a file for a moment. On Linux and Mac nothing can lock it, so its text is cut off instead.
        var info = library.PathOf("c.bin") + ".info.json";
        var text = File.ReadAllText(info);
        File.WriteAllText(info, text[..10]);
        Age("c.bin");
        var partial = library.Look();
        Assert.Equal(["b.bin", "a.bin"], partial.Recordings.Select(r => r.Name));
        Assert.Equal(partial.Mark, library.Look().Mark);
        File.WriteAllText(info, text);
        File.SetLastWriteTimeUtc(info, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(writes - 1));
        Assert.Equal(3, library.Look().Recordings.Count);
        Assert.NotEqual(partial.Mark, library.Look().Mark);

        // The owner deletes a file by hand.
        File.Delete(library.PathOf("b.bin"));
        Assert.Equal(["c.bin", "a.bin"], library.Look().Recordings.Select(r => r.Name));

        async Task AddAsync(string name, byte content)
        {
            var info = new RecordingInfo { Name = name, CardPath = name, Size = 1, Crc32 = CrcOf([content]), DownloadedAt = new DateTimeOffset(2026, 1, content, 0, 0, 0, TimeSpan.Zero) };
            await library.ReceiveAsync(info, new MemoryStream([content]), default);
            Age(name);
        }

        // Each write has a time of its own, long ago.
        void Age(string name) => File.SetLastWriteTimeUtc(library.PathOf(name) + ".info.json", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(writes++));
    }

    private static string CrcOf(byte[] bytes) =>
        System.IO.Hashing.Crc32.HashToUInt32(bytes).ToString("X8", CultureInfo.InvariantCulture);
}
