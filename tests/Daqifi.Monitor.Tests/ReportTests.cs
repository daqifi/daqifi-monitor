using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Web;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace Daqifi.Monitor.Tests;

public sealed class ReportTests
{
    private static readonly DateTimeOffset _start = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly Sensor _oven = new()
    {
        Input = 5, Name = "Печь 2", Unit = "°C", Kind = SensorKind.TwoPoints, VoltsA = 0, ValueA = 0, VoltsB = 1, ValueB = 100, CalibratedOn = new DateOnly(2026, 11, 3),
    };

    /// <summary>Two files of an hour, and one of ten minutes. AI5 is at 1 V, but at 3 V for one sample after half an hour.</summary>
    private static async Task<TestSetup> RecordAsync(bool isStopped = true, int minutes = 130)
    {
        var setup = new TestSetup();
        setup.Board.Volts = (input, at) => input != 5 ? 2 : (at - _start.AddMinutes(30)).Duration() < TimeSpan.FromSeconds(0.04) ? 3 : 1;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(_oven);
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(minutes);
        if (isStopped)
        {
            await setup.Engine.StopAsync(default);
            await setup.PassMinutesAsync(3);
        }

        return setup;
    }

    private static Task<RecordingSummary> SummaryAsync(TestSetup setup, ReportScope? scope = null) =>
        RecordingSummary.ReadAsync(setup.Library, scope ?? new ReportScope(null), default);

    private static string TextOf(TestSetup setup, RecordingSummary summary) =>
        TextOf(RecordingReport.Write(summary, setup.Time.LocalTimeZone, setup.Time.GetUtcNow(), setup.Engine.AlarmsOf(summary)));

    [Fact(DisplayName = "INV-171: A report has the values of all its files, with their times, and no peak is lost")]
    public async Task A_report_has_the_values_of_all_files()
    {
        await using var setup = await RecordAsync();
        var summary = await SummaryAsync(setup);

        Assert.Equal(3, summary.Files.Count);
        Assert.Equal(78_000, summary.Rows);
        AssertTimes(_start, _start.AddMinutes(130), summary);
        var oven = summary.Channels[1];
        Assert.Equal((5, "Печь 2", "°C", 78_000L), (oven.Input, oven.Name, oven.Unit, oven.Count));
        Assert.Equal(300, oven.Highest!.Value, 0);
        Assert.Equal(_start.AddMinutes(30), oven.HighestAt, TimeSpan.FromSeconds(0.1));
        Assert.Equal(100, oven.Lowest!.Value, 0);
        Assert.Equal(100, oven.Mean!.Value, 0);
        var slot = (int)(TimeSpan.FromMinutes(30) / (summary.PictureLength / RecordingSummary.Slots));
        Assert.Equal(oven.Highest, oven.High[slot]);
        Assert.Null(oven.High[^1]);

        var text = TextOf(setup, summary);
        Assert.Contains("Greenhouse", text);
        Assert.Contains("Печь 2 (°C)", text);
        Assert.Contains("0 V is 0 °C, 1 V is 100 °C", text.Replace('\n', ' '));
        Assert.Contains("calibrated on 2026-11-03", text.Replace('\n', ' '));
        Assert.Contains("at 2026-12-31 05:30:00 -07:00", text);
        Assert.Contains("No sample of a recording is missing.", text);
    }

    /// <summary>An hour at 10 samples a second. AI5 is at 300 °C from minute 10 to 20, and the limit is 200 °C.</summary>
    private static async Task<TestSetup> RecordHotAsync(bool withoutCard = false)
    {
        var setup = new TestSetup();
        setup.Board.Volts = (input, at) => input == 5 && at >= _start.AddMinutes(10) && at < _start.AddMinutes(20) ? 3 : 1;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(_oven);
        setup.Engine.SetLimit(new ValueLimit { Input = 5, High = 200 });
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);
        await setup.PassMinutesAsync(60);
        await setup.Engine.StopAsync(default);
        await setup.PassMinutesAsync(3);
        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count == 1);
        return setup;
    }

    [Theory(DisplayName = "INV-198: A report has the alarms of its recordings, with the limit, the farthest value, and who confirmed them")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_report_has_the_alarms(bool withoutCard)
    {
        await using var setup = await RecordHotAsync(withoutCard);
        Assert.Contains("Nobody", TextOf(setup, await SummaryAsync(setup)));
        var alarm = setup.Engine.View().ValueAlarms[0];
        Assert.Contains(setup.Library.List(), r => r.Recording == alarm.SeenIn);
        setup.Engine.Alarms.Confirm(alarm.Id, "Ana Ruiz");

        var text = TextOf(setup, await SummaryAsync(setup)).Replace('\n', ' ');

        Assert.Contains("Печь 2 (AI5)", text);
        Assert.Contains("Above 200 °C, highest 299.9", text);
        Assert.Contains("2026-12-31 05:10:0", text);
        Assert.Contains("2026-12-31 05:20:0", text);
        Assert.Contains("Ana Ruiz, 2026-12-31 06:0", text);

        // AI0 stays the same, and its scale still has two numbers.
        Assert.DoesNotContain("E-", text);
    }

    [Fact(DisplayName = "INV-198: An alarm of another time, another input or another recording is not in the report")]
    public async Task An_alarm_of_another_recording_is_not_in_the_report()
    {
        await using var setup = await RecordHotAsync();
        var whole = await SummaryAsync(setup);
        Assert.Single(setup.Engine.AlarmsOf(whole).Alarms);

        Assert.Empty(setup.Engine.AlarmsOf(await SummaryAsync(setup, new ReportScope(null, _start.AddMinutes(30)))).Alarms);
        Assert.Single(setup.Engine.AlarmsOf(await SummaryAsync(setup, new ReportScope(null, _start.AddMinutes(15), _start.AddMinutes(16)))).Alarms);

        // Two files of one name, and the alarm came between them, in a recording with another name. That one stays the recording of the alarm.
        var file = whole.Files[0].Info;
        var bytes = await File.ReadAllBytesAsync(setup.Library.PathOf(file.Name));
        File.Delete(setup.Library.PathOf(file.Name));
        foreach (var (name, label, from) in new[] { ("a.bin", "A", -120), ("b.bin", "B", 0), ("c.bin", "A", 120) })
        {
            var at = _start.AddMinutes(from);
            await setup.Library.ReceiveAsync(file with { Name = name, CardPath = name, Recording = label == "B" ? file.Recording : name, Label = label, StartedAt = at, FirstSampleAt = at }, new MemoryStream(bytes), default);
        }

        Assert.Empty(setup.Engine.AlarmsOf(await SummaryAsync(setup, new ReportScope(null, Label: "A"))).Alarms);
        Assert.Single(setup.Engine.AlarmsOf(await SummaryAsync(setup, new ReportScope(null, Label: "B"))).Alarms);
    }

    [Fact(DisplayName = "INV-198: When one recording begins in the second in which another one ends, each report has its own alarms")]
    public async Task Each_report_has_its_own_alarms_at_the_border_of_two_recordings()
    {
        await using var setup = await RecordAsync(minutes: 10);
        var file = Assert.Single(setup.Library.List());
        var bytes = await File.ReadAllBytesAsync(setup.Library.PathOf(file.Name));
        File.Delete(setup.Library.PathOf(file.Name));

        // The last sample of A is at 12:09:59.95 and the first one of B at 12:10:00.15, or both are in one second.
        foreach (var moved in new[] { 0.05, 0.5 })
        {
            foreach (var (name, at) in new[] { ("a.bin", _start.AddSeconds(moved)), ("b.bin", _start.AddMinutes(10).AddSeconds(moved + 0.1)) })
            {
                await setup.Library.ReceiveAsync(file with { Name = name, CardPath = name, Recording = name, StartedAt = at, FirstSampleAt = at }, new MemoryStream(bytes), default);
            }

            var end = _start.AddMinutes(10);
            var path = Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "border.json");
            ValueAlarm Alarm(int id, double began, double ended, string? recording) => new()
            {
                Id = id, Input = 5, Name = "Oven", Unit = "°C", Setup = "", Side = AlarmSide.High, Limit = 200, Began = end.AddSeconds(began), Ended = end.AddSeconds(ended), SeenIn = recording,
            };
            PrivateFile.Write(path, new SavedAlarms { Alarms = [Alarm(1, -60, 0, "a.bin"), Alarm(2, 0, 60, "b.bin"), Alarm(3, 1, 60, null), Alarm(4, -60, -1, null)] });
            var book = new AlarmBook(path, setup.Time);
            async Task<long[]> In(string name) => [.. ReportAlarms.Of(await SummaryAsync(setup, new ReportScope(name)), book.All(), book.MissingUntil, _ => false).Alarms.Select(a => a.Id).Order()];

            var (ofA, ofB) = (await In("a.bin"), await In("b.bin"));
            Assert.Equal([1, 4], ofA);
            Assert.Equal([2, 3], ofB);
        }
    }

    [Fact(DisplayName = "INV-198: When two recordings cover the same time, each report has its own alarms, and one that went on is in each recording that it went through")]
    public async Task Each_report_has_its_own_alarms_when_the_clock_went_back()
    {
        await using var setup = await RecordAsync(minutes: 10);
        var file = Assert.Single(setup.Library.List());
        var bytes = await File.ReadAllBytesAsync(setup.Library.PathOf(file.Name));
        File.Delete(setup.Library.PathOf(file.Name));
        foreach (var name in new[] { "a.bin", "b.bin", "c.bin" })
        {
            await setup.Library.ReceiveAsync(file with { Name = name, CardPath = name, Recording = name }, new MemoryStream(bytes), default);
        }

        ValueAlarm Alarm(int id, string? seenIn) => new()
        {
            Id = id, Input = 5, Name = "Oven", Unit = "°C", Setup = "", Side = AlarmSide.High, Limit = 200, Began = _start.AddMinutes(5), Ended = _start.AddMinutes(7.5), SeenIn = seenIn,
        };
        var path = Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "same.json");
        PrivateFile.Write(path, new SavedAlarms { Alarms = [Alarm(1, "a.bin"), Alarm(2, "b.bin"), Alarm(3, "a.bin\nb.bin"), Alarm(4, null)] });
        var book = new AlarmBook(path, setup.Time);
        async Task<long[]> In(string name) => [.. ReportAlarms.Of(await SummaryAsync(setup, new ReportScope(name)), book.All(), book.MissingUntil, _ => false).Alarms.Select(a => a.Id).Order()];

        var (ofA, ofB, ofC) = (await In("a.bin"), await In("b.bin"), await In("c.bin"));
        Assert.Equal([1, 3, 4], ofA);
        Assert.Equal([2, 3, 4], ofB);
        Assert.Equal([4], ofC);
    }

    [Fact(DisplayName = "INV-198: An alarm keeps each recording that it went through, also those before it was one")]
    public async Task An_alarm_keeps_its_recordings()
    {
        await using var setup = new TestSetup();
        var book = new AlarmBook(Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "names.json"), setup.Time);
        var watch = new LimitWatch(book);
        var limit = new ValueLimit { Input = 5, High = 200, AfterSeconds = 5 };
        void Take(int from, int to, double volts, string recording)
        {
            var times = new WatchedTimes(recording);
            for (var second = from; second < to; second++)
            {
                watch.Take(_start.AddSeconds(second), TimeSpan.FromSeconds(second), volts, _oven, limit, times);
            }
        }

        // It begins in A, after 5 seconds it is an alarm in B, and it goes on through C into D, where it is well again. E is later.
        Take(0, 3, 5, "a.bin");
        Take(3, 20, 5, "b.bin");
        Take(20, 30, 5, "c.bin");
        Take(30, 40, 5, "d.bin");
        Take(40, 120, 0, "d.bin");
        Take(120, 130, 0, "e.bin");

        var alarm = Assert.Single(book.All());
        Assert.NotNull(alarm.Ended);
        Assert.Equal("a.bin\nb.bin\nc.bin\nd.bin", alarm.SeenIn);
    }

    [Fact(DisplayName = "INV-199: A report says that alarms can be missing when the full list has removed one of its time, also after a restart")]
    public async Task A_report_says_when_the_full_list_has_removed_an_alarm()
    {
        await using var setup = await RecordAsync(minutes: 10);
        var summary = await SummaryAsync(setup);
        var path = Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "full.json");
        ValueAlarm Alarm(int id, double minute, bool isConfirmed) => new()
        {
            Id = id, Input = 5, Name = "Oven", Unit = "°C", Setup = "", Side = AlarmSide.High, Limit = 200, Began = _start.AddMinutes(minute), Ended = _start.AddMinutes(minute + 0.5), ConfirmedAt = isConfirmed ? _start.AddMinutes(20) : null,
        };
        // The oldest one stays, because nobody has confirmed it. So its time says nothing about what is missing.
        PrivateFile.Write(path, new SavedAlarms { Alarms = [Alarm(1, -60, false), Alarm(2, 5, true), .. Enumerable.Range(3, AlarmBook.Kept - 3).Select(i => Alarm(i, 60, false))] });
        var book = new AlarmBook(path, setup.Time);
        ReportAlarms Of(AlarmBook list) => ReportAlarms.Of(summary, list.All(), list.MissingUntil, _ => false);
        Assert.Equal((1, false), (Of(book).Alarms.Count, Of(book).IsCut));

        book.Begin(Alarm(0, 70, false));
        Assert.Single(Of(book).Alarms);
        book.Begin(Alarm(0, 80, false));

        Assert.Empty(Of(book).Alarms);
        Assert.True(Of(book).IsCut);
        Assert.True(Of(new AlarmBook(path, setup.Time)).IsCut);

        // An older version did not write down that it had removed one.
        PrivateFile.Write(path, PrivateFile.Read<SavedAlarms>(path)! with { RemovedUntil = null });
        Assert.True(Of(new AlarmBook(path, setup.Time)).IsCut);
    }

    [Fact(DisplayName = "INV-199: Without an alarm in the list, a report does not say that the values were good, and says if alarms can be missing")]
    public async Task A_report_says_if_alarms_can_be_missing()
    {
        await using var setup = await RecordAsync(minutes: 10);
        var summary = await SummaryAsync(setup);
        string Text(ReportAlarms? alarms) => TextOf(RecordingReport.Write(summary, setup.Time.LocalTimeZone, setup.Time.GetUtcNow(), alarms)).Replace('\n', ' ');

        Assert.Contains("only from times in which a limit was set", TextOf(setup, summary).Replace('\n', ' '));
        Assert.Contains("does not have the list of alarms", Text(null));
        Assert.Contains("2 files were not read for alarms yet", Text(new ReportAlarms([], 2, false)));
        Assert.DoesNotContain("does not reach back", TextOf(setup, summary));

        var old = Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "value-alarms.json.unreadable");
        await File.WriteAllTextAsync(old, "{");
        File.SetLastWriteTimeUtc(old, _start.AddMinutes(5).UtcDateTime);
        Assert.Contains("does not reach back", TextOf(setup, summary).Replace('\n', ' '));
        File.SetLastWriteTimeUtc(old, _start.AddMinutes(-5).UtcDateTime);
        Assert.DoesNotContain("does not reach back", TextOf(setup, summary).Replace('\n', ' '));
    }

    [Fact(DisplayName = "INV-198, INV-199: A long list of alarms ends with the number of those that are left out")]
    public async Task A_long_list_of_alarms_says_what_is_left_out()
    {
        await using var setup = await RecordAsync(minutes: 10);
        var summary = await SummaryAsync(setup);
        var many = Enumerable.Range(0, 130).Select(i => new ValueAlarm
        {
            Id = i, Input = 5, Name = "Oven", Unit = "°C", Setup = "", Side = AlarmSide.NoValue, Began = _start.AddMinutes(i), Ended = _start.AddMinutes(i).AddSeconds(30), EndedBecause = "the recording was stopped",
        }).ToList();

        var text = TextOf(RecordingReport.Write(summary, setup.Time.LocalTimeZone, setup.Time.GetUtcNow(), new ReportAlarms(many, 0, false))).Replace('\n', ' ');

        Assert.Equal(100, Regex.Count(text, "No value"));
        Assert.Contains("the first 100. 30 later ones", text);
    }

    [Theory(DisplayName = "INV-200: A report has the limits with which the values were compared, and from when to when")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_report_has_the_limits(bool withoutCard)
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(_oven);
        setup.Engine.SetLimit(new ValueLimit { Input = 5, Low = 10, High = 200, AfterSeconds = 60 });
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);
        await setup.PassMinutesAsync(130);
        await setup.Engine.StopAsync(default);
        await setup.PassMinutesAsync(3);
        var summary = await SummaryAsync(setup);
        Assert.True(summary.Files.Count > 1);
        Assert.All(summary.Files, f => Assert.Single(f.Info.Watched));

        var (limits, from, to) = Assert.Single(WatchedTime.Of(summary.Files));
        Assert.Equal((5, 10d, 200d, 60), (limits.Input, limits.Low, limits.High, limits.AfterSeconds));
        Assert.Equal(summary.From!.Value, from, TimeSpan.FromSeconds(0.15));
        Assert.InRange(summary.To!.Value - to, TimeSpan.Zero, TimeSpan.FromSeconds(1.1));
        Assert.Contains("below 10 °C or above 200 °C for 60 seconds", TextOf(setup, summary).Replace('\n', ' '));

        // In a chosen time, the limits are those of that time.
        var half = await SummaryAsync(setup, new ReportScope(null, _start.AddMinutes(30), _start.AddMinutes(90)));
        (_, from, to) = Assert.Single(WatchedTime.Of(half.Files));
        AssertTimes(from, to, half);
    }

    [Fact(DisplayName = "INV-200: A limit that the owner changes, turns off or sets later is in the report only for the samples that were compared with it")]
    public async Task A_changed_limit_has_two_times()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(_oven);
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        await setup.PassMinutesAsync(10);
        setup.Engine.SetLimit(new ValueLimit { Input = 5, High = 200 });
        await setup.PassMinutesAsync(10);
        setup.Engine.SetLimit(new ValueLimit { Input = 5, High = 250 });
        await setup.PassMinutesAsync(10);
        setup.Engine.RemoveLimit(5);
        await setup.PassMinutesAsync(10);
        setup.Engine.SetLimit(new ValueLimit { Input = 5, High = 250 });
        await setup.PassMinutesAsync(10);
        await setup.Engine.StopAsync(default);
        await setup.PassMinutesAsync(3);

        var times = WatchedTime.Of((await SummaryAsync(setup)).Files);

        Assert.Equal([200d, 250d, 250d], times.Select(t => t.Limits.High!.Value));
        Assert.Equal([10, 20, 40], times.Select(t => (int)Math.Round((t.From - _start).TotalMinutes)));
        Assert.Equal([20, 30, 50], times.Select(t => (int)Math.Round((t.To - _start).TotalMinutes)));
    }

    [Fact(DisplayName = "INV-200: A limit counts only for the seconds that were compared with it, not for one that did not end or whose limit changed")]
    public async Task Only_compared_seconds_have_a_limit()
    {
        await using var setup = new TestSetup();
        var watch = new LimitWatch(new AlarmBook(Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "seconds.json"), setup.Time));
        var times = new WatchedTimes("a.bin");
        void Take(double second, ValueLimit limit, WatchedTimes file) => watch.Take(_start.AddSeconds(second), TimeSpan.FromSeconds(second), 2.5, _oven, limit, file);
        var (low, high) = (new ValueLimit { Input = 5, High = 200 }, new ValueLimit { Input = 5, High = 300 });

        Take(0, low, times);
        Take(0.5, high, times);
        Assert.Empty(times.ToList());

        Take(0.9, high, times);
        Take(1.1, high, times);
        Take(1.6, high, times);
        var one = Assert.Single(times.ToList());
        Assert.Equal((300d, 0.5, 0.9), (one.High, one.From.TotalSeconds, one.To.TotalSeconds));

        // The last second belongs to the file of its samples, also when the next file ends it. Ten minutes without a sample divide the time.
        var next = new WatchedTimes("b.bin");
        Take(602, high, next);
        Take(603, high, next);
        Take(1300, high, next);
        Take(1301, high, next);
        Assert.Equal(1.6, Assert.Single(times.ToList()).To.TotalSeconds);
        Assert.Equal([(602d, 603d), (1300d, 1300d)], next.ToList().Select(t => (t.From.TotalSeconds, t.To.TotalSeconds)));
    }

    [Theory(DisplayName = "INV-200: Two files with the same limit are one time only if the second one begins soon")]
    [InlineData(1, 1)]
    [InlineData(300, 2)]
    public async Task Files_far_apart_have_two_times(int minutesApart, int lines)
    {
        await using var setup = await RecordAsync(minutes: 10);
        var file = Assert.Single(setup.Library.List());
        var bytes = await File.ReadAllBytesAsync(setup.Library.PathOf(file.Name));
        File.Delete(setup.Library.PathOf(file.Name));
        var length = TimeSpan.FromMinutes(10);
        foreach (var (name, at) in new[] { ("a.bin", _start), ("b.bin", _start + length + TimeSpan.FromMinutes(minutesApart)) })
        {
            await setup.Library.ReceiveAsync(file with { Name = name, CardPath = name, Recording = name, StartedAt = at, FirstSampleAt = at, Watched = [new WatchedTime(5, "Oven", "°C", null, 200, 5, TimeSpan.Zero, length)] }, new MemoryStream(bytes), default);
        }

        Assert.Equal(lines, WatchedTime.Of((await SummaryAsync(setup)).Files).Count);
    }

    [Fact(DisplayName = "INV-200: A limit that was set after the recording is not in its report")]
    public async Task A_later_limit_is_not_in_the_report()
    {
        await using var setup = await RecordAsync(minutes: 10);
        setup.Engine.SetLimit(new ValueLimit { Input = 5, High = 200 });
        await setup.PassMinutesAsync(3);

        var summary = await SummaryAsync(setup);

        Assert.Empty(WatchedTime.Of(summary.Files));
        Assert.Contains("do not say that the monitor compared", TextOf(setup, summary).Replace('\n', ' '));
    }

    [Fact(DisplayName = "INV-172: A report is about the time that the owner chose, to the sample, or about one file")]
    public async Task A_report_is_about_the_chosen_time()
    {
        await using var setup = await RecordAsync();
        var summary = await SummaryAsync(setup, new ReportScope(null, _start.AddMinutes(50), _start.AddMinutes(70)));
        Assert.Equal(2, summary.Files.Count);
        Assert.Equal(12_000, summary.Rows);
        AssertTimes(_start.AddMinutes(50), _start.AddMinutes(70), summary);
        Assert.Contains("2026-12-31 05:50:00 -07:00 to 2026-12-31 06:10:00 -07:00", TextOf(setup, summary));

        var second = setup.Library.List().OrderBy(r => r.SamplesFrom).ElementAt(1);
        Assert.Equal(second.Name, Assert.Single((await SummaryAsync(setup, new ReportScope(second.Name))).Files).Info.Name);
        Assert.Equal(3, (await SummaryAsync(setup, new ReportScope(null, Label: "Greenhouse"))).Files.Count);
        await Assert.ThrowsAsync<MonitorException>(() => SummaryAsync(setup, new ReportScope(null, Label: "Another")));
        await Assert.ThrowsAsync<MonitorException>(() => SummaryAsync(setup, new ReportScope(null, _start.AddDays(1))));
    }

    [Fact(DisplayName = "INV-173: A report says what is missing, and never calls a recording complete that is not")]
    public async Task A_report_says_what_is_missing()
    {
        await using var setup = new TestSetup(isUsb: true);
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(20);
        setup.Board.FailWrite(TimeSpan.FromSeconds(4));
        await setup.PassMinutesAsync(41);

        var summary = await SummaryAsync(setup);
        var gap = Assert.Single(summary.Gaps);
        Assert.Equal((40, 40, 1), (gap.Missing, summary.Missing, summary.GapCount));
        var text = TextOf(setup, summary);
        Assert.Contains("40 samples are lost", text);
        Assert.Contains("something is missing or not known", text);
        Assert.DoesNotContain("No sample of a recording is missing", text);
        Assert.Contains("samples are missing.", text);
    }

    [Fact(DisplayName = "INV-174: A report has the checksum of each original file, and tells when a file has changed or can't be read")]
    public async Task A_report_tells_when_a_file_has_changed()
    {
        await using var setup = await RecordAsync();
        var files = setup.Library.List().OrderBy(r => r.SamplesFrom).Select(r => setup.Library.PathOf(r.Name)).ToList();
        var text = TextOf(setup, await SummaryAsync(setup)).Replace("\n", "");
        Assert.All(files, f => Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f))), text));
        Assert.Contains("Unchanged since they came to the monitor", text);

        var bytes = await File.ReadAllBytesAsync(files[0]);
        bytes[^3] ^= 1;
        await File.WriteAllBytesAsync(files[0], bytes);
        File.Delete(files[1]);
        await File.WriteAllBytesAsync(files[1], []);
        var summary = await SummaryAsync(setup);
        Assert.Contains("has changed since it came", summary.Files[0].Problem);
        text = TextOf(setup, summary);
        Assert.DoesNotContain("Unchanged since they came", text);
        Assert.Contains("changed or not readable", text);
    }

    [Fact(DisplayName = "INV-172, INV-173, INV-174: A file that can't be read is named if it can belong to the chosen time, and alone it gives no report")]
    public async Task A_file_that_cannot_be_read_is_named()
    {
        await using var setup = await RecordAsync();
        var first = setup.Library.List().OrderBy(r => r.SamplesFrom).First();
        using var locked = new FileStream(setup.Library.PathOf(first.Name), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var summary = await SummaryAsync(setup, new ReportScope(null, _start.AddMinutes(50), _start.AddMinutes(70)));
        Assert.Equal(first.Name, summary.Files[0].Info.Name);
        var text = TextOf(setup, summary);
        Assert.Contains("changed or not readable", text);
        Assert.DoesNotContain("No sample of a recording is missing", text);
        Assert.DoesNotContain("Unchanged since they came", text);

        var refused = await Assert.ThrowsAsync<MonitorException>(() => SummaryAsync(setup, new ReportScope(null, To: _start.AddMinutes(30))));
        Assert.Contains($"{first.Name}: It can't be read", refused.Message);
    }

    [Theory(DisplayName = "INV-172, INV-173, INV-174: A file that lost its end or was replaced is named, also if what is left lies before the chosen time")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shortened_file_is_named(bool isReplaced)
    {
        await using var setup = await RecordAsync();
        var files = setup.Library.List().OrderBy(r => r.SamplesFrom).Select(r => setup.Library.PathOf(r.Name)).ToList();
        var bytes = await File.ReadAllBytesAsync(files[isReplaced ? 2 : 0]);
        await File.WriteAllBytesAsync(files[0], isReplaced ? bytes : bytes[..(bytes.Length / 2)]);

        var summary = await SummaryAsync(setup, new ReportScope(null, _start.AddMinutes(50), _start.AddMinutes(70)));
        Assert.Equal(6_000, summary.Rows);
        Assert.Contains("has changed since it came", summary.Files[0].Problem);
        var text = TextOf(setup, summary);
        Assert.Contains("changed or not readable", text);
        Assert.Contains("something is missing or not known", text);
        Assert.DoesNotContain("No sample of a recording is missing", text);
        Assert.DoesNotContain("Unchanged since they came", text);
    }

    [Theory(DisplayName = "INV-172, INV-174: A file without a known time is named, unless it came before the chosen time")]
    [InlineData(40, false)]
    [InlineData(300, true)]
    public async Task A_file_without_a_time_is_named(int cameAfterMinutes, bool isNamed)
    {
        await using var setup = await RecordAsync();
        var undated = new RecordingInfo { Name = "old.bin", CardPath = "old.bin", Size = 1, Crc32 = "", DownloadedAt = _start.AddMinutes(cameAfterMinutes) };
        await setup.Library.ReceiveAsync(undated with { Crc32 = System.IO.Hashing.Crc32.HashToUInt32([1]).ToString("X8", CultureInfo.InvariantCulture) }, new MemoryStream([1]), default);

        var summary = await SummaryAsync(setup, new ReportScope(null, _start.AddMinutes(50), _start.AddMinutes(70)));
        Assert.Equal(12_000, summary.Rows);
        Assert.Equal(isNamed, summary.Files.Any(f => f.Info.Name == "old.bin"));
        Assert.Equal(!isNamed, TextOf(setup, summary).Contains("No sample of a recording is missing", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "INV-171: Each input has its own values, also with unused inputs before it")]
    public async Task Each_input_has_its_own_values()
    {
        await using var setup = new TestSetup();
        setup.Board.Volts = (input, _) => input;
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan() with { Channels = [1, 2, 4] }, default);
        await setup.PassMinutesAsync(61);
        var summary = await SummaryAsync(setup);
        Assert.Equal([(1, 1d), (2, 2d), (4, 4d)], summary.Channels.Select(c => (c.Input, Math.Round(c.Mean!.Value, 2))));
    }

    [Fact(DisplayName = "INV-175: A report names the board that made the recording, and claims no standard")]
    public async Task A_report_names_the_board()
    {
        await using var setup = await RecordAsync();
        var board = setup.Library.List()[0].Board!;
        Assert.Equal(setup.Engine.View().Board!.Serial, board.Serial);
        var text = TextOf(setup, await SummaryAsync(setup)).Replace('\n', ' ');
        Assert.Contains($"serial number {board.Serial}, firmware {board.Firmware}", text);
        Assert.Contains("It does not say that a process, a sensor or this computer meets a standard or a regulation.", text);
    }

    [Fact(DisplayName = "INV-171: A sensor that changed between two files has a line and a picture for each setup")]
    public async Task A_changed_sensor_has_two_lines()
    {
        await using var setup = await RecordAsync(isStopped: false);
        setup.Engine.SetSensor(_oven with { ValueB = 200 });
        await setup.PassMinutesAsync(120);
        var summary = await SummaryAsync(setup);
        Assert.Equal([0, 5, 5], summary.Channels.Select(c => c.Input));
        Assert.Equal([100d, 200d], summary.Channels.Skip(1).Select(c => Math.Round(c.Lowest!.Value)));
    }

    /// <summary>The first and the last sample lie less than one step of 0.1 s inside the time.</summary>
    private static void AssertTimes(DateTimeOffset from, DateTimeOffset to, RecordingSummary summary)
    {
        Assert.InRange(summary.From!.Value, from, from.AddSeconds(0.1));
        Assert.InRange(summary.To!.Value, to.AddSeconds(-0.1), to);
    }

    /// <summary>The words of all pages, as a reader of the file can select them. A line of the page is a line here.</summary>
    internal static string TextOf(byte[] pdf)
    {
        var text = new StringBuilder();
        using var document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        foreach (var page in document.Pages)
        {
            var fonts = page.Resources!.Elements.GetDictionary("/Font")!;
            var maps = fonts.Elements.Keys.ToDictionary(k => k, k => MapOf(fonts.Elements.GetDictionary(k)!));
            var font = "";
            var content = Encoding.Latin1.GetString(ContentOf(page));
            foreach (Match match in Regex.Matches(content, @"(/F\d+) [\d.-]+ Tf|<([0-9A-Fa-f]+)> ?Tj|\(((?:\\.|[^\\)])*)\) ?Tj", RegexOptions.Singleline))
            {
                if (match.Groups[1].Success)
                {
                    font = match.Groups[1].Value;
                }
                else if (match.Groups[2].Success && maps[font] is { } map)
                {
                    text.AppendJoin("", match.Groups[2].Value.Chunk(4).Select(c => map[int.Parse(c, NumberStyles.HexNumber, CultureInfo.InvariantCulture)])).Append('\n');
                }
                else
                {
                    text.Append(Regex.Replace(match.Groups[3].Value, @"\\(.)", "$1")).Append('\n');
                }
            }
        }

        return text.ToString();
    }

    private static byte[] ContentOf(PdfPage page) =>
        [.. page.Contents.Elements.Select(e => e is PdfReference { Value: PdfDictionary d } ? d : (PdfDictionary)e).SelectMany(d => d.Stream.UnfilteredValue.Append((byte)'\n'))];

    private static Dictionary<int, string>? MapOf(PdfDictionary font)
    {
        if (font.Elements.GetDictionary("/ToUnicode") is not { } unicode)
        {
            return null;
        }

        var map = new Dictionary<int, string>();
        foreach (Match m in Regex.Matches(Encoding.Latin1.GetString(unicode.Stream.UnfilteredValue), "<([0-9A-Fa-f]{4})>\\s*<([0-9A-Fa-f]{4})>\\s*<([0-9A-Fa-f]{4})>"))
        {
            map[Convert.ToInt32(m.Groups[1].Value, 16)] = ((char)Convert.ToInt32(m.Groups[3].Value, 16)).ToString();
        }

        return map;
    }
}
