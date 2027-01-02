using System.Globalization;
using System.IO.Compression;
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

    [Theory(DisplayName = "INV-027: The table has the offset of the recording, in whichever time zone the computer is")]
    [InlineData("2026-11-01T01:30:00-06:00", "2026-11-01T01:30:00.0000000-06:00,")] // The hour that comes twice in autumn in Denver.
    [InlineData("2026-11-01T01:30:00-07:00", "2026-11-01T01:30:00.0000000-07:00,")]
    [InlineData("2026-07-01T12:00:00+05:45", "2026-07-01T12:00:00.0000000+05:45,")]
    [InlineData("2026-07-01T12:00:00+00:00", "2026-07-01T12:00:00.0000000+00:00,")]
    public async Task The_table_has_the_offset_of_the_recording(string firstSampleAt, string expected)
    {
        await using var setup = new TestSetup();
        await ReceiveAsync(setup.Library, "a.bin", [100, 200], 2);
        var info = setup.Library.Find("a.bin")! with { FirstSampleAt = DateTimeOffset.Parse(firstSampleAt, CultureInfo.InvariantCulture) };
        using var table = new StringWriter();

        await setup.Library.WriteCsvAsync(info, table, default);

        Assert.StartsWith(expected, table.ToString().Split('\n')[1]);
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

    [Fact(DisplayName = "INV-180: A chart opens when the disk does not take its picture, and when the saved picture is broken")]
    public async Task A_chart_opens_when_its_picture_can_not_be_kept()
    {
        await using var setup = new TestSetup();
        await ReceiveAsync(setup.Library, "a.bin", [100, 200], 2);
        var info = setup.Library.Find("a.bin")!;
        var saved = setup.Library.PathOf($"a.bin.{info.Crc32}.preview.json");

        // Nothing can be written over a folder.
        Directory.CreateDirectory(saved + ".new");
        Assert.Equal(2, (await setup.Library.GetPreviewAsync(info, default)).Rows);
        Assert.False(File.Exists(saved));

        Directory.Delete(saved + ".new");
        foreach (var broken in new[] { "{\"rows\": ", "{}", "{\"series\": [{\"name\": \"AI0\"}]}" })
        {
            await File.WriteAllTextAsync(saved, broken);
            Assert.Equal(2, (await setup.Library.GetPreviewAsync(info, default)).Rows);
            Assert.Contains("\"rows\": 2", await File.ReadAllTextAsync(saved));
        }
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

    [Theory(DisplayName = "INV-077, INV-089: The verdict about a recording says what is missing, and what nobody knows")]
    [InlineData(100, 0, 100L, true, HealthState.Complete, null)]
    [InlineData(100, 0, 110L, true, HealthState.Complete, null)]                       // one second at the end
    [InlineData(100, 0, 111L, true, HealthState.Gaps, "11 of 111 samples are missing.")]
    [InlineData(100, 1, 101L, true, HealthState.Gaps, "1 of 101 samples are missing.")]
    [InlineData(100, 7, 127L, true, HealthState.Gaps, "27 of 127 samples are missing.")]  // 7 in the middle, 20 at the end
    [InlineData(100, 7, null, true, HealthState.Gaps, "7 of 107 samples are missing.")]
    [InlineData(100, 0, 500L, false, HealthState.Unknown, "Some of its files are still on the SD card.")]
    [InlineData(100, 7, 500L, false, HealthState.Gaps, "7 of 107 samples are missing.")]
    [InlineData(100, 0, null, true, HealthState.Unknown, "The board has no counters of it any more, so the monitor can't tell if the end is missing.")]
    [InlineData(0, 0, 0L, true, HealthState.Unknown, "The board has no counters of it any more, so the monitor can't tell if the end is missing.")]
    public async Task The_verdict_says_what_is_missing(int rows, int lost, long? counted, bool isWhole, HealthState state, string? text)
    {
        await using var setup = new TestSetup();
        // At 10 Hz. The gap is in the middle.
        var stamps = Enumerable.Range(1, rows).Select(row => (uint)((row + (row <= rows / 2 ? 0 : lost)) * 100));
        await ReceiveAsync(setup.Library, "a.bin", stamps, counted);

        Assert.Equal(new RecordingHealth(state, text), await setup.Library.CheckAsync("a.bin", isWhole, default));
        Assert.Equal(new RecordingHealth(state, text), setup.Library.Find("a.bin")!.Health);
    }

    [Theory(DisplayName = "INV-027, INV-136: A later file begins at the time that the clock of the board gives it")]
    [InlineData(1_000u, 1_000u)]
    [InlineData(uint.MaxValue - 2_000, 1_000u)]    // the clock begins again inside of the first file
    [InlineData(uint.MaxValue - 5_050, 1_000u)]    // and between two files
    [InlineData(1_000u, 1_000_000_000u)]           // and every 4.3 s, which is less than one file
    public async Task A_later_file_begins_at_the_time_of_the_board(uint stamp, uint ticksPerSecond)
    {
        await using var setup = new TestSetup();
        var library = setup.Library;
        // 50 samples in each of twelve files, at 10 Hz. Five are lost after the first file.
        for (var part = 0; part < 12; part++)
        {
            var from = part * 50 + (part == 0 ? 0 : 5);
            await ReceiveAsync(library, NameOf(part), Enumerable.Range(from, 50).Select(i => unchecked(stamp + (uint)i * (ticksPerSecond / 10))), ticksPerSecond: ticksPerSecond);
        }

        await library.PlacePartsAsync("log.bin", default);

        for (var part = 1; part < 12; part++)
        {
            Assert.Equal(_start.AddSeconds(part * 5 + 0.5), library.Find(NameOf(part))!.SamplesFrom);
        }
    }

    [Fact(DisplayName = "INV-027, INV-136: After a file that is not here, no later one gets a time")]
    public async Task After_a_file_that_is_not_here_no_later_one_gets_a_time()
    {
        await using var setup = new TestSetup();
        var library = setup.Library;
        foreach (var part in (int[])[0, 1, 3, 4])
        {
            await ReceiveAsync(library, NameOf(part), Enumerable.Range(part * 50 + 1, 50).Select(i => (uint)i * 100));
        }

        await library.PlacePartsAsync("log.bin", default);

        Assert.Equal(_start.AddSeconds(5), library.Find(NameOf(1))!.SamplesFrom);
        Assert.Null(library.Find(NameOf(3))!.SamplesFrom);
        Assert.Null(library.Find(NameOf(4))!.SamplesFrom);

        // The missing file comes.
        await ReceiveAsync(library, NameOf(2), Enumerable.Range(101, 50).Select(i => (uint)i * 100));
        await library.CheckAsync("log.bin", isWhole: true, default);

        Assert.Equal(_start.AddSeconds(20), library.Find(NameOf(4))!.SamplesFrom);
    }

    [Theory(DisplayName = "INV-077: Samples lost between two files are missing, also when they are less than a second")]
    [InlineData(0, 150L, HealthState.Complete, null)]
    [InlineData(0, 155L, HealthState.Complete, null)]                                // less than a second at the end
    [InlineData(5, 155L, HealthState.Gaps, "5 of 155 samples are missing.")]
    [InlineData(5, null, HealthState.Gaps, "5 of 155 samples are missing.")]
    [InlineData(5, 175L, HealthState.Gaps, "25 of 175 samples are missing.")]       // and 20 at the end
    public async Task Samples_lost_between_two_files_are_missing(int lost, long? counted, HealthState state, string? text)
    {
        await using var setup = new TestSetup();
        for (var part = 2; part >= 0; part--)
        {
            // The clock of the board begins again in the second file.
            var from = part * 50 + (part == 2 ? lost : 0);
            await ReceiveAsync(setup.Library, NameOf(part), Enumerable.Range(from, 50).Select(i => unchecked(uint.MaxValue - 7_777 + (uint)i * 100)), counted);
        }

        Assert.Equal(new RecordingHealth(state, text), await setup.Library.CheckAsync("log.bin", isWhole: true, default));
    }

    private static readonly DateTimeOffset _start = new(2026, 12, 31, 8, 0, 0, TimeSpan.FromHours(-7));

    private static string NameOf(int part) => part == 0 ? "log.bin" : $"log-{part}.bin";

    /// <summary>A file of samples at 10 Hz, after the message about the board that begins each file.</summary>
    [Fact(DisplayName = "INV-186, INV-184, INV-185: The ZIP of a month has its whole files, and they can go back")]
    public async Task The_zip_of_a_month_has_its_whole_files_and_they_can_go_back()
    {
        await using var setup = new TestSetup();

        // The last half hour of July in Denver is August in Berlin.
        await ReceiveAsync(setup.Library, "a.bin", [100, 200], 2, startedAt: new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.FromHours(-6)));
        await ReceiveAsync(setup.Library, "b.bin", [100, 200, 300], 3, startedAt: new DateTimeOffset(2026, 7, 31, 23, 30, 0, TimeSpan.FromHours(-6)));
        await ReceiveAsync(setup.Library, "c.bin", [100], 1, startedAt: new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.FromHours(-6)));
        await setup.Library.CheckAsync("b.bin", true, default);
        var july = setup.Library.InMonth("2026-07");
        Assert.Equal(["a.bin", "b.bin"], july.Select(r => r.Name));

        using var bytes = new MemoryStream();
        await setup.Library.WriteZipAsync(july, bytes, default);

        var folder = Directory.CreateTempSubdirectory("monitor-zip-").FullName;
        try
        {
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Read))
            {
                // A ZIP keeps the time of the clock, without its zone.
                Assert.Equal(new DateTime(2026, 7, 31, 23, 30, 0), zip.GetEntry("b.bin")!.LastWriteTime.DateTime);
                zip.ExtractToDirectory(folder);
            }

            var back = new RecordingLibrary(folder);
            Assert.Equal(["b.bin", "a.bin"], back.List().Select(r => r.Name));
            Assert.Equal(HealthState.Complete, back.Find("b.bin")!.Health!.State);
            Assert.All(july, r => Assert.Equal(File.ReadAllBytes(setup.Library.PathOf(r.Name)), File.ReadAllBytes(back.PathOf(r.Name))));
            Assert.Equal(3, (await back.GetPreviewAsync(back.Find("b.bin")!, default)).Rows);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory(DisplayName = "INV-184: A ZIP without one of its files never looks whole")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_zip_without_one_of_its_files_never_looks_whole(bool isGone)
    {
        await using var setup = new TestSetup();
        await ReceiveAsync(setup.Library, "a.bin", [100, 200], 2);
        await ReceiveAsync(setup.Library, "b.bin", [100, 200], 2);
        var all = setup.Library.List();
        var last = setup.Library.PathOf(all[^1].Name);
        if (isGone)
        {
            File.Delete(last);
        }
        else
        {
            await File.WriteAllBytesAsync(last, (await File.ReadAllBytesAsync(last))[..^3]);
        }

        using var bytes = new MemoryStream();
        await Assert.ThrowsAnyAsync<Exception>(() => setup.Library.WriteZipAsync(all, bytes, default));

        Assert.NotEqual(0, bytes.Length);
        Assert.Throws<InvalidDataException>(() => new ZipArchive(bytes, ZipArchiveMode.Read).Entries.Count);
    }

    [Theory(DisplayName = "INV-184: A file that changes while the ZIP is made never looks whole")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_changes_while_the_zip_is_made_never_looks_whole(bool isShorter)
    {
        await using var setup = new TestSetup();

        // More than one read of it. Random bytes stay as long as they are in the ZIP.
        var content = new byte[1_000_000];
        new Random(1).NextBytes(content);
        await setup.Library.ReceiveAsync(
            new RecordingInfo { Name = "a.bin", CardPath = "a.bin", Size = content.Length, Crc32 = CrcOf(content) }, new MemoryStream(content), default);
        using var bytes = new ChangingStream(() =>
        {
            using var file = new FileStream(setup.Library.PathOf("a.bin"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            if (isShorter)
            {
                file.SetLength(500_000);
            }
            else
            {
                file.Seek(-1, SeekOrigin.End);
                file.WriteByte((byte)~content[^1]);
            }
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => setup.Library.WriteZipAsync(setup.Library.List(), bytes, default));

        Assert.True(bytes.Length > 400_000);
        Assert.Throws<InvalidDataException>(() => new ZipArchive(bytes, ZipArchiveMode.Read).Entries.Count);
    }

    /// <summary>Does something after the first bytes of the file are here.</summary>
    private sealed class ChangingStream(Action change) : MemoryStream
    {
        private Action? _change = change;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            Change();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            Change();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            Change();
        }

        private void Change()
        {
            if (Length > 1_000)
            {
                Interlocked.Exchange(ref _change, null)?.Invoke();
            }
        }
    }

    private static async Task ReceiveAsync(RecordingLibrary library, string name, IEnumerable<uint> stamps, long? counted = null, uint ticksPerSecond = 1_000, DateTimeOffset? startedAt = null)
    {
        using var file = new MemoryStream();
        new DaqifiOutMessage { MsgTimeStamp = 77, TimestampFreq = ticksPerSecond, AnalogInPortNum = 16, AnalogInRes = 4096 }.WriteDelimitedTo(file);
        foreach (var stamp in stamps)
        {
            new DaqifiOutMessage { MsgTimeStamp = stamp, AnalogInData = { 100 } }.WriteDelimitedTo(file);
        }

        var bytes = file.ToArray();
        var info = new RecordingInfo
        {
            Name = name,
            CardPath = name,
            Recording = name.Split('-', '.')[0] + ".bin",
            Size = bytes.Length,
            Crc32 = CrcOf(bytes),
            RateHz = 10,
            Counted = counted,
            StartedAt = startedAt ?? (name.Contains('-', StringComparison.Ordinal) ? null : _start),
        };
        await library.ReceiveAsync(info, new MemoryStream(bytes), default);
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

    /// <summary>The header is 3 bytes long, each sample 2.</summary>
    [Theory(DisplayName = "INV-077: The simulated board puts at least one whole sample into each file")]
    [InlineData(1, 3)]
    [InlineData(3, 3)]
    [InlineData(6, 2)]
    [InlineData(100, 1)]
    public void SimulatedBoardSplits(long limit, int files)
    {
        byte[] header = [2, 8, 1], samples = [1, 10, 1, 11, 1, 12];

        var parts = Simulation.SimulatedBoard.Split([.. header, .. samples], limit).Take(10).ToList();

        Assert.Equal(files, parts.Count);
        Assert.All(parts, p => Assert.Equal(header, p.Take(3)));
        Assert.Equal(samples, parts.SelectMany(p => p.Skip(3)));
        Assert.Equal(header, Assert.Single(Simulation.SimulatedBoard.Split(header, limit).Take(10)));
    }

    private static string CrcOf(byte[] bytes) =>
        System.IO.Hashing.Crc32.HashToUInt32(bytes).ToString("X8", CultureInfo.InvariantCulture);
}
