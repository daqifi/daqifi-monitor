using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Web;

namespace Daqifi.Monitor.Tests;

public sealed class ValueAlarmTests
{
    private static readonly DateTimeOffset _start = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    /// <summary>1 V is 100 °C.</summary>
    private static Sensor Oven(int input = 5) => new()
    {
        Input = input, Name = "Oven 2", Unit = "°C", Kind = SensorKind.TwoPoints, VoltsA = 0, ValueA = 0, VoltsB = 1, ValueB = 100,
    };

    private static ValueLimit Limit(double? low = null, double? high = 200, int after = 0) => new() { Input = 5, Low = low, High = high, AfterSeconds = after };

    private sealed class Messages : IAlertSender
    {
        public List<string> Sent { get; } = [];
        public bool Fails { get; set; }

        public Task SendAsync(string text, CancellationToken ct)
        {
            if (Fails)
            {
                throw new HttpRequestException("No internet.");
            }

            Sent.Add(text);
            return Task.CompletedTask;
        }
    }

    /// <summary>A book in a folder of its own, and samples ten times a second.</summary>
    private sealed class Bench : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("monitor-alarms-").FullName;
        private LimitWatch _watch;

        public Bench()
        {
            Book = new AlarmBook(Path, Time);
            _watch = new LimitWatch(Book);
        }

        public string Path => System.IO.Path.Combine(_folder, "value-alarms.json");
        public ManualTime Time { get; } = new();
        public AlarmBook Book { get; private set; }
        public ValueLimit Limit { get; set; } = Limit();
        public Sensor Sensor { get; set; } = Oven();
        public Messages Messages { get; } = new();
        public bool IsStopped { get; set; }

        public void Feed(double seconds, Func<double, double> volts)
        {
            var (times, from) = (new WatchedTimes("log.bin"), Time.GetUtcNow());
            for (var i = 0; i < seconds * 10; i++)
            {
                _watch.Take(Time.GetUtcNow(), Time.GetUtcNow() - from, volts(i / 10.0), Sensor, Limit, times);
                Time.Skip(TimeSpan.FromMilliseconds(100));
            }
        }

        public void Feed(double seconds, double volts) => Feed(seconds, _ => volts);

        public void Restart()
        {
            Book = new AlarmBook(Path, Time);
            _watch = new LimitWatch(Book);
        }

        public Task SendAsync() => new ValueAlerts(Book, Messages, Time, () => IsStopped, () => null).SendAsync(default);

        public void Dispose() => Directory.Delete(_folder, recursive: true);
    }

    [Fact(DisplayName = "INV-161: An alarm begins after the chosen time outside, and ends after a minute inside")]
    public void An_alarm_begins_and_ends()
    {
        using var bench = new Bench { Limit = Limit(low: 50, high: 200, after: 30) };
        bench.Feed(20, 1);
        bench.Feed(20, 2.5);
        bench.Feed(20, 1);
        Assert.Empty(bench.Book.All());

        bench.Feed(40, 2.5);
        var alarm = Assert.Single(bench.Book.All());
        Assert.Equal((AlarmSide.High, 200, _start.AddSeconds(60)), (alarm.Side, alarm.Limit, alarm.Began));

        bench.Feed(30, 1);
        bench.Feed(5, 3);
        bench.Feed(50, 1);
        Assert.Null(Assert.Single(bench.Book.All()).Ended);
        bench.Feed(15, 1);
        alarm = Assert.Single(bench.Book.All());
        Assert.Equal(_start.AddSeconds(135), alarm.Ended);
        Assert.Equal(300, alarm.Worst!.Value, 6);

        bench.Feed(40, 0.4);
        Assert.Equal((AlarmSide.Low, 50), (bench.Book.All()[1].Side, bench.Book.All()[1].Limit));
    }

    [Fact(DisplayName = "INV-161: The mean of a second counts, so noise makes no alarm and hides none")]
    public void The_mean_of_a_second_counts()
    {
        using var quiet = new Bench();
        quiet.Feed(60, t => (int)Math.Round(t * 10) % 10 == 0 ? 2.5 : 1.9);
        Assert.Empty(quiet.Book.All());

        using var hot = new Bench { Limit = Limit(after: 30) };
        hot.Feed(40, t => (int)Math.Round(t * 10) % 10 == 0 ? 1.9 : 2.1);
        Assert.Single(hot.Book.All());
    }

    [Fact(DisplayName = "INV-161: The time outside begins again after a gap in the samples")]
    public void The_time_outside_begins_again_after_a_gap()
    {
        using var bench = new Bench { Limit = Limit(after: 30) };
        bench.Feed(20, 2.5);
        bench.Time.Skip(TimeSpan.FromMinutes(5));
        bench.Feed(20, 2.5);
        Assert.Empty(bench.Book.All());
        bench.Feed(15, 2.5);
        Assert.Equal(_start.AddSeconds(320), Assert.Single(bench.Book.All()).Began);
    }

    [Fact(DisplayName = "INV-162: A sensor without a value is an alarm, and it does not end the one for its limit")]
    public void A_sensor_without_a_value_is_an_alarm()
    {
        using var bench = new Bench
        {
            Sensor = new Sensor { Input = 5, Name = "Water", Unit = "°C", Kind = SensorKind.ThermistorToGround, R25 = 10_000, Beta = 3950, Resistor = 10_000, Supply = 3.3 },
            Limit = Limit(high: 40),
        };
        bench.Feed(10, 1.65);
        Assert.Empty(bench.Book.All());
        bench.Feed(10, 0.5);
        bench.Feed(90, 3.3);

        Assert.Equal([AlarmSide.High, AlarmSide.NoValue], bench.Book.All().Select(a => a.Side));
        Assert.All(bench.Book.All(), a => Assert.Null(a.Ended));
        Assert.Contains("look at its wire", bench.Book.All()[1].BeginText(TimeZoneInfo.Utc, bench.Time.GetUtcNow()));
    }

    [Fact(DisplayName = "INV-162: Seconds without a value count neither as outside nor as well")]
    public void Seconds_without_a_value_do_not_count()
    {
        using var bench = new Bench
        {
            Sensor = new Sensor { Input = 5, Name = "Water", Unit = "°C", Kind = SensorKind.ThermistorToGround, R25 = 10_000, Beta = 3950, Resistor = 10_000, Supply = 3.3 },
            Limit = Limit(high: 40, after: 30),
        };
        IEnumerable<ValueAlarm> TooHot() => bench.Book.All().Where(a => a.Side == AlarmSide.High);

        bench.Feed(20, 0.5);
        bench.Feed(5, 3.3);
        bench.Feed(20, 0.5);
        Assert.Empty(TooHot());
        bench.Feed(20, 0.5);
        Assert.Equal(_start.AddSeconds(25), Assert.Single(TooHot()).Began);

        bench.Feed(2, 1.65);
        bench.Feed(90, 3.3);
        bench.Feed(50, 1.65);
        Assert.Null(Assert.Single(TooHot()).Ended);
        bench.Feed(15, 1.65);
        Assert.Equal(_start.AddSeconds(157), Assert.Single(TooHot()).Ended);
    }

    [Fact(DisplayName = "INV-163: A message goes out at the begin, every 15 minutes until somebody confirms, and at the end")]
    public async Task Messages_come_until_somebody_confirms()
    {
        using var bench = new Bench();
        bench.Feed(5, 2.5);
        await bench.SendAsync();
        await bench.SendAsync();
        Assert.Equal(["DAQiFi Monitor: Oven 2 is 250.0 °C, above the limit of 200 °C since 05:00."], bench.Messages.Sent);

        bench.Time.Skip(TimeSpan.FromMinutes(14));
        await bench.SendAsync();
        Assert.Single(bench.Messages.Sent);
        bench.Restart();
        bench.Time.Skip(TimeSpan.FromMinutes(1));
        await bench.SendAsync();
        Assert.Equal("DAQiFi Monitor: Oven 2 is still above the limit of 200 °C. It was 250.0 °C at 05:00. Nobody has confirmed this alarm yet.", bench.Messages.Sent[1]);

        bench.Book.Confirm(1, " Dana ");
        bench.Time.Skip(TimeSpan.FromHours(1));
        await bench.SendAsync();
        Assert.Equal(2, bench.Messages.Sent.Count);

        bench.Feed(70, 1);
        await bench.SendAsync();
        await bench.SendAsync();
        Assert.Equal(3, bench.Messages.Sent.Count);
        Assert.Equal("DAQiFi Monitor: Oven 2 is well again since 06:15. The highest value was 250.0 °C.", bench.Messages.Sent[2]);
    }

    [Fact(DisplayName = "INV-163: A message that did not go out is sent later, and an alarm that is over by then is one message")]
    public async Task A_message_that_did_not_go_out_is_sent_later()
    {
        using var bench = new Bench();
        bench.Messages.Fails = true;
        bench.Feed(60, 2.5);
        await Assert.ThrowsAsync<HttpRequestException>(bench.SendAsync);
        bench.Feed(70, 1);
        bench.Messages.Fails = false;

        await bench.SendAsync();
        await bench.SendAsync();

        Assert.Equal(["DAQiFi Monitor: Oven 2 was above the limit of 200 °C from 05:00 to 05:01. The highest value was 250.0 °C."], bench.Messages.Sent);
    }

    /// <summary>As on a Raspberry Pi without internet: after a power cut its clock can go on days in the past.</summary>
    [Fact(DisplayName = "INV-163: A clock that goes back ends an open alarm, and the next one has its messages")]
    public async Task A_clock_that_goes_back_ends_an_open_alarm()
    {
        using var bench = new Bench();
        bench.Feed(5, 2.5);
        await bench.SendAsync();

        bench.Time.Off = TimeSpan.FromDays(-3);
        bench.Book.CloseWhatIsAhead(bench.Time.GetUtcNow());
        bench.Feed(5, 2.5);
        await bench.SendAsync();
        await bench.SendAsync();
        Assert.Equal(3, bench.Messages.Sent.Count);
        Assert.Contains("The clock of the computer went back, so the alarm of Oven 2 ended in the list.", bench.Messages.Sent[1]);
        Assert.Contains("Oven 2 is 250.0 °C, above the limit", bench.Messages.Sent[2]);
        Assert.Equal((_start.AddSeconds(3), "the clock of the computer went back"), (bench.Book.All()[0].Ended, bench.Book.All()[0].EndedBecause));
        Assert.Contains("the clock of the computer went back", bench.Book.ToCsv());

        bench.Time.Skip(TimeSpan.FromMinutes(15));
        await bench.SendAsync();
        Assert.Contains("is still above", bench.Messages.Sent[3]);
    }

    [Theory(DisplayName = "INV-163: A clock that was days ahead and comes back holds no message up")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clock_that_was_ahead_holds_no_message_up(bool isOver)
    {
        using var bench = new Bench();
        bench.Time.Off = TimeSpan.FromDays(3);
        bench.Feed(5, 2.5);
        await bench.SendAsync();
        bench.Feed(70, isOver ? 1 : 2.5);

        bench.Time.Off = TimeSpan.Zero;
        bench.Book.CloseWhatIsAhead(bench.Time.GetUtcNow());
        await bench.SendAsync();
        await bench.SendAsync();

        Assert.Equal(2, bench.Messages.Sent.Count);
        Assert.Contains(isOver ? "is well again since Jan 3, 05:00" : "The clock of the computer went back", bench.Messages.Sent[1]);
        var alarm = Assert.Single(bench.Book.All());
        Assert.True(alarm.Ended > alarm.Began);
    }

    /// <summary>The samples stop, so the alarm is from before the wrong days, and only its messages are from them.</summary>
    [Fact(DisplayName = "INV-163: A reminder from a clock that was days ahead does not hold the next one up")]
    public async Task A_reminder_from_a_wrong_day_holds_none_up()
    {
        using var bench = new Bench();
        bench.Feed(5, 2.5);
        await bench.SendAsync();
        bench.Time.Off = TimeSpan.FromDays(3);
        await bench.SendAsync();
        Assert.Equal(2, bench.Messages.Sent.Count);

        bench.Time.Off = TimeSpan.Zero;
        bench.Book.CloseWhatIsAhead(bench.Time.GetUtcNow());
        await bench.SendAsync();
        await bench.SendAsync();
        Assert.Equal(3, bench.Messages.Sent.Count);
        bench.Time.Skip(TimeSpan.FromMinutes(15));
        await bench.SendAsync();
        Assert.Equal(4, bench.Messages.Sent.Count);
        Assert.Null(bench.Book.All()[0].Ended);
    }

    [Theory(DisplayName = "INV-161: When the clock repeats the time of an old alarm, a new one begins")]
    [InlineData(false)]
    [InlineData(true)]
    public void A_clock_that_repeats_a_time_hides_no_alarm(bool restarts)
    {
        using var bench = new Bench();
        bench.Feed(180, 2.5);
        bench.Feed(90, 1);
        Assert.NotNull(Assert.Single(bench.Book.All()).Ended);

        bench.Time.Off = TimeSpan.FromSeconds(-240);
        bench.Book.CloseWhatIsAhead(bench.Time.GetUtcNow());
        if (restarts)
        {
            bench.Restart();
        }

        bench.Feed(30, 2.5);
        Assert.Equal([false, true], bench.Book.All().Select(a => a.Ended is null));
        Assert.Null(bench.Book.All()[0].EndedBecause);
    }

    [Fact(DisplayName = "INV-163: After a stop of the recording, no message comes again")]
    public async Task After_a_stop_no_message_comes_again()
    {
        using var bench = new Bench();
        bench.Feed(5, 2.5);
        await bench.SendAsync();
        bench.IsStopped = true;
        bench.Time.Skip(TimeSpan.FromHours(1));
        await bench.SendAsync();
        bench.Book.CloseAtStop();
        await bench.SendAsync();

        Assert.Single(bench.Messages.Sent);
        Assert.Equal("the recording was stopped", bench.Book.All()[0].EndedBecause);
    }

    [Fact(DisplayName = "INV-165: The list keeps who confirmed an alarm and when, and nobody can change that")]
    public void The_list_keeps_who_confirmed()
    {
        using var bench = new Bench();
        bench.Feed(5, 2.5);
        foreach (var name in new[] { null, " ", "=1+1", "a\nb", new string('a', 61) })
        {
            Assert.Contains("Write your name", Assert.Throws<MonitorException>(() => bench.Book.Confirm(1, name)).Message);
        }

        Assert.Throws<MonitorException>(() => bench.Book.Confirm(7, "Dana"));
        bench.Book.Confirm(1, "Dana, \"night\"");
        Assert.Contains("has confirmed this alarm already", Assert.Throws<MonitorException>(() => bench.Book.Confirm(1, "Kim")).Message);
        bench.Restart();

        Assert.Equal(("Dana, \"night\"", _start.AddSeconds(5)), (bench.Book.All()[0].ConfirmedBy, bench.Book.All()[0].ConfirmedAt));
        Assert.Equal(
            "2026-12-31T12:00:00Z,,AI5,Oven 2,°C,above,200,250,\"Dana, \"\"night\"\"\",2026-12-31T12:00:05Z,,\"0 V is 0 °C, 1 V is 100 °C\"",
            bench.Book.ToCsv().Split('\n')[1]);
    }

    [Fact(DisplayName = "INV-165: A confirmation that can't be kept is refused")]
    public void A_confirmation_that_can_not_be_kept_is_refused()
    {
        using var bench = new Bench();
        bench.Feed(5, 2.5);
        Directory.CreateDirectory(bench.Path + ".new");
        Assert.Contains("could not be kept", Assert.Throws<MonitorException>(() => bench.Book.Confirm(1, "Dana")).Message);
        Assert.Null(bench.Book.All()[0].ConfirmedBy);
        Directory.Delete(bench.Path + ".new");
        bench.Book.Confirm(1, "Dana");
    }

    [Fact(DisplayName = "INV-165: A full list drops the oldest alarm that needs nobody, and never an open one")]
    public void A_full_list_drops_no_open_alarm()
    {
        using var bench = new Bench();
        var old = new ValueAlarm { Id = 1, Input = 1, Name = "a", Unit = "V", Setup = "", Side = AlarmSide.High, Began = _start, LastAt = _start, IsEndTold = true };
        var done = old with { Ended = _start, ConfirmedAt = _start, ConfirmedBy = "Dana" };
        PrivateFile.Write(bench.Path, new SavedAlarms { Alarms = [old, .. Enumerable.Range(2, AlarmBook.Kept - 1).Select(i => done with { Id = i })] });
        bench.Restart();

        bench.Feed(5, 2.5);

        var ids = bench.Book.All().Select(a => a.Id).ToList();
        Assert.Equal((AlarmBook.Kept, 1L, 3L, AlarmBook.Kept + 1L), (ids.Count, ids[0], ids[1], ids[^1]));
    }

    /// <summary>The page asks for its state every 5 seconds, also over a phone.</summary>
    [Fact(DisplayName = "INV-165: Hundreds of alarms that nobody confirmed do not make the page heavy")]
    public void Hundreds_of_alarms_do_not_make_the_page_heavy()
    {
        using var bench = new Bench();
        var old = new ValueAlarm
        {
            Id = 1, Input = 1, Name = "Oven 2", Unit = "°C", Setup = Oven().Text, Side = AlarmSide.High, Limit = 200, Last = 250, Worst = 250,
            Began = _start, LastAt = _start, WatchedAt = _start, ToldAt = _start, IsEndTold = true,
        };
        PrivateFile.Write(bench.Path, new SavedAlarms { Alarms = [old, .. Enumerable.Range(2, AlarmBook.Kept - 1).Select(i => old with { Id = i, Ended = _start })] });
        bench.Restart();

        var shown = bench.Book.ToShow();

        Assert.Equal(AlarmBook.Kept, shown[0].Id);
        Assert.Equal(1, shown[^1].Id);
        Assert.Equal(AlarmBook.Kept, bench.Book.Unconfirmed);
        Assert.InRange(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(shown).Length, 1000, 20_000);
    }

    [Fact(DisplayName = "INV-164, INV-168: Without a limit nothing is an alarm, and a limit that has no answer is refused")]
    public async Task A_limit_that_has_no_answer_is_refused()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        Assert.Contains("a name and a unit first", Assert.Throws<MonitorException>(() => setup.Engine.SetLimit(Limit())).Message);
        setup.Engine.SetSensor(Oven());
        foreach (var (wrong, reason) in new[]
                 {
                     (Limit(high: null), "lowest value"), (Limit(200, 200), "must be less"), (Limit(high: double.NaN), "Give numbers"),
                     (Limit(after: -1), "0 to 3600"), (Limit(after: 3601), "0 to 3600"),
                 })
        {
            Assert.Contains(reason, Assert.Throws<MonitorException>(() => setup.Engine.SetLimit(wrong)).Message);
        }

        Assert.Empty(setup.Engine.View().Limits);
        setup.Board.Volts = (_, _) => 4;
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        await setup.PassMinutesAsync(3);
        Assert.Empty(setup.Engine.View().ValueAlarms);

        setup.Engine.SetLimit(Limit(-10.5, 200, 30));
        Assert.Equal("Oven 2 gives an alarm now if it is below -10.5 °C or above 200 °C for 30 seconds.", setup.Engine.View().Events[0].Text);
        Assert.Contains("are in °C", Assert.Throws<MonitorException>(() => setup.Engine.SetSensor(Oven() with { Unit = "°F" })).Message);
        setup.Restart();
        Assert.Equal(-10.5, Assert.Single(setup.Engine.View().Limits).Low);
    }

    [Fact(DisplayName = "INV-161, INV-167: A live recording gives the alarm within seconds, also for a sensor set up after its start")]
    public async Task A_live_recording_gives_the_alarm()
    {
        await using var setup = new TestSetup();
        setup.Board.Volts = (_, _) => 1;
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit(after: 5));
        await setup.PassMinutesAsync(1);
        var hotFrom = setup.Time.GetUtcNow().AddSeconds(20);
        setup.Board.Volts = (input, at) => input == 5 && at >= hotFrom ? 3 : 1;
        await setup.PassMinutesAsync(1);

        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count == 1);
        var alarm = setup.Engine.View().ValueAlarms[0];
        Assert.InRange((alarm.Began - hotFrom).TotalSeconds, -2, 2);
        Assert.Equal(300, alarm.Last!.Value, 0);
        Assert.Contains(setup.Engine.View().Events, e => e.IsProblem && e.Text.StartsWith("Oven 2 is ", StringComparison.Ordinal) && e.Text.Contains("above the limit of 200 °C since", StringComparison.Ordinal));

        setup.Board.Volts = (_, _) => 1;
        await setup.PassMinutesAsync(2);
        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms[0].Ended is not null);
        Assert.Null(alarm.EndedBecause);
    }

    [Fact(DisplayName = "INV-166: During a recording to the card, each file is read once for alarms when it comes")]
    public async Task Files_of_the_card_are_read_for_alarms()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit(after: 60));
        var from = setup.Time.GetUtcNow();
        setup.Board.Volts = (input, at) => input == 5 && at >= from.AddMinutes(10) && at < from.AddMinutes(20) ? 3 : 1;
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(30);
        Assert.Empty(setup.Engine.View().ValueAlarms);
        await setup.PassMinutesAsync(31);

        var alarm = Assert.Single(setup.Engine.View().ValueAlarms);
        Assert.InRange((alarm.Began - from).TotalMinutes, 9.9, 10.1);
        Assert.InRange((alarm.Ended!.Value - from).TotalMinutes, 19.9, 20.1);
        setup.Restart();
        await setup.PassMinutesAsync(2);
        Assert.Single(setup.Engine.View().ValueAlarms);
    }

    [Theory(DisplayName = "INV-161, INV-166: A clock that goes back hides no alarm, and brings none from before the limit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clock_that_goes_back_hides_no_alarm(bool withoutCard)
    {
        await using var setup = new TestSetup(isUsb: withoutCard);
        setup.Board.Volts = (_, _) => 3;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);
        await setup.PassMinutesAsync(62);
        setup.Board.Volts = (_, _) => 1;
        await setup.PassMinutesAsync(1);

        // After some days the book forgets the names of the files, and knows only until when it has read them.
        PrivateFile.Write(Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "value-alarms.json"), new SavedAlarms { ReadUntil = setup.Time.GetUtcNow() });
        setup.Restart();
        setup.Engine.SetLimit(Limit());
        setup.Time.Off = TimeSpan.FromDays(-3);
        await setup.PassMinutesAsync(70);
        Assert.Empty(setup.Engine.View().ValueAlarms);

        setup.Board.Volts = (_, _) => 2.5;
        await setup.PassMinutesAsync(62);
        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count > 0);
        Assert.Equal(250, Assert.Single(setup.Engine.View().ValueAlarms).Last!.Value, 0);

        // It goes back once more. The open alarm ends, and the value that is still outside begins another one.
        setup.Time.Off = TimeSpan.FromDays(-6);
        await setup.PassMinutesAsync(70);
        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count == 2);
        setup.Board.Volts = (_, _) => 1;
        await setup.PassMinutesAsync(70);
        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms[0].Ended is not null);

        var alarms = setup.Engine.View().ValueAlarms;
        Assert.Equal([null, "the clock of the computer went back"], alarms.Select(a => a.EndedBecause));
        Assert.All(alarms, a => Assert.True(a.Ended >= a.Began));
        Assert.True(alarms[0].Ended <= setup.Time.GetUtcNow());
    }

    /// <summary>Without a copy each hour, one file goes on for weeks, and its times are still from the old clock.</summary>
    [Fact(DisplayName = "INV-161: After the clock went back, one long live file gives one new alarm, and not one each minute")]
    public async Task A_long_live_file_follows_the_clock()
    {
        await using var setup = new TestSetup(isUsb: true);
        setup.Board.Volts = (_, _) => 2.5;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit());
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { WithoutCard = true }, default);
        await setup.PassMinutesAsync(5);
        setup.Time.Off = TimeSpan.FromDays(-3);
        await setup.PassMinutesAsync(10);
        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count == 2);

        var alarm = setup.Engine.View().ValueAlarms[0];
        Assert.Null(alarm.Ended);
        Assert.InRange(setup.Time.GetUtcNow() - alarm.LastAt, TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(2));
    }

    /// <summary>The clock is days behind until the computer has internet again, and the file goes on.</summary>
    [Theory(DisplayName = "INV-161, INV-164: A limit that is set after the clock came right counts in the same live file")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_limit_counts_after_the_clock_came_right(bool startsBehind)
    {
        await using var setup = new TestSetup(isUsb: true);
        setup.Board.Volts = (_, _) => 2.5;
        setup.Time.Off = startsBehind ? TimeSpan.FromDays(-3) : TimeSpan.Zero;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit(high: 300));
        await setup.Engine.StartAsync(TestSetup.Plan(collectEvery: null) with { WithoutCard = true }, default);
        var file = setup.Engine.View().Current!.Name;
        await setup.PassMinutesAsync(5);
        setup.Time.Off = TimeSpan.FromDays(-3);
        await setup.PassMinutesAsync(10);
        setup.Time.Off = TimeSpan.Zero;
        await setup.PassMinutesAsync(3);
        Assert.Equal(file, setup.Engine.View().Current!.Name);
        setup.Engine.SetLimit(Limit());
        var from = setup.Time.GetUtcNow();
        await setup.PassMinutesAsync(3);

        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count > 0);
        var alarm = Assert.Single(setup.Engine.View().ValueAlarms);
        Assert.Null(alarm.Ended);
        Assert.InRange(alarm.Began - from, TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(2));
    }

    [Theory(DisplayName = "INV-161, INV-166: The alarm is about its own input, also with unused inputs before it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_alarm_is_about_its_own_input(bool withoutCard)
    {
        await using var setup = new TestSetup();
        setup.Board.Volts = (input, _) => input == 1 ? 3 : 1;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven() with { Input = 1 });
        setup.Engine.SetSensor(Oven() with { Input = 2, Name = "Oven 3" });
        setup.Engine.SetLimit(Limit() with { Input = 1 });
        setup.Engine.SetLimit(Limit() with { Input = 2 });
        await setup.Engine.StartAsync(TestSetup.Plan() with { Channels = [1, 2], WithoutCard = withoutCard }, default);
        await setup.PassMinutesAsync(withoutCard ? 3 : 62);

        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count > 0);
        var alarm = Assert.Single(setup.Engine.View().ValueAlarms);
        Assert.Equal((1, 300d), (alarm.Input, Math.Round(alarm.Last!.Value)));
    }

    [Fact(DisplayName = "INV-166: An alarm goes on from one file of the card to the next, and the stop ends it")]
    public async Task An_alarm_goes_on_in_the_next_file()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit());
        var from = setup.Time.GetUtcNow();
        setup.Board.Volts = (input, at) => input == 5 && at >= from.AddMinutes(50) ? 3 : 1;
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(125);
        var alarm = Assert.Single(setup.Engine.View().ValueAlarms);
        Assert.Null(alarm.Ended);
        Assert.True(alarm.LastAt > from.AddMinutes(110));

        await setup.StopAsync();
        await setup.PassMinutesAsync(1);
        Assert.Equal("the recording was stopped", Assert.Single(setup.Engine.View().ValueAlarms).EndedBecause);
    }

    [Theory(DisplayName = "INV-163: A stop ends an alarm at its last sample, also when the value was well again for less than a minute")]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_stop_ends_an_alarm_at_its_last_sample(bool withoutCard, bool isWell)
    {
        await using var setup = new TestSetup();
        setup.Board.Volts = (_, _) => 3;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit());
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = withoutCard }, default);
        await setup.PassMinutesAsync(3);
        var wellFrom = setup.Time.GetUtcNow();
        setup.Board.Volts = (input, at) => input == 5 && isWell && at >= wellFrom ? 1 : 3;
        setup.Time.Skip(TimeSpan.FromSeconds(20));
        await setup.Engine.StopAsync(default);
        var stoppedAt = setup.Time.GetUtcNow();
        await setup.PassMinutesAsync(3);

        var alarm = Assert.Single(setup.Engine.View().ValueAlarms);
        Assert.Equal("the recording was stopped", alarm.EndedBecause);
        Assert.InRange((alarm.Ended!.Value - stoppedAt).TotalSeconds, -3, 1);
    }

    [Theory(DisplayName = "INV-163: A stop ends the alarm of a limit at the last sample, also when the sensor had no value any more")]
    [InlineData(0, 10, 2)]
    [InlineData(30, 75, 1)]
    public void A_stop_ends_an_alarm_without_a_value_at_its_last_sample(int after, int hotFor, int alarms)
    {
        using var bench = new Bench
        {
            Sensor = new Sensor { Input = 5, Name = "Water", Unit = "°C", Kind = SensorKind.ThermistorToGround, R25 = 10_000, Beta = 3950, Resistor = 10_000, Supply = 3.3 },
            Limit = Limit(high: 40, after: after),
        };
        bench.Feed(hotFor, 0.5);
        bench.Feed(100 - hotFor, 3.3);
        bench.Time.Skip(TimeSpan.FromMinutes(1));
        bench.Book.TrySaveAgain();
        bench.Restart();
        bench.Book.CloseAtStop();

        Assert.Equal(alarms, bench.Book.All().Count);
        Assert.All(bench.Book.All(), a => Assert.InRange((a.Ended!.Value - _start).TotalSeconds, 97, 100));
    }

    [Fact(DisplayName = "INV-167: A list of alarms that can't be written ends no recording, and is written later")]
    public async Task A_full_disk_ends_no_recording()
    {
        await using var setup = new TestSetup();
        setup.Board.Volts = (_, _) => 1;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit());
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        var path = Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "value-alarms.json");
        Directory.CreateDirectory(path + ".new");
        Directory.CreateDirectory(setup.StatePath + ".new");
        setup.Board.Volts = (_, _) => 3;
        await setup.PassMinutesAsync(2);
        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count == 1);
        Assert.NotNull(setup.Engine.View().LiveRows);
        Assert.False(File.Exists(path));

        Directory.Delete(path + ".new");
        Directory.Delete(setup.StatePath + ".new");
        await setup.PassMinutesAsync(1);
        Assert.Single(new AlarmBook(path, setup.Time).All());
        Assert.Contains("above the limit of 200", await File.ReadAllTextAsync(setup.StatePath));
        Assert.NotNull(setup.Engine.View().LiveRows);
        // The file that still runs is not in the library. So the recording has no second part.
        Assert.Empty(setup.Library.List());
    }

    [Fact(DisplayName = "INV-164: A change of a limit that can't be kept changes nothing, and the owner hears it")]
    public async Task A_change_that_can_not_be_kept_changes_nothing()
    {
        await using var setup = new TestSetup();
        setup.Board.Volts = (_, _) => 3;
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        Directory.CreateDirectory(setup.StatePath + ".new");
        Assert.Contains("can't save this", Assert.Throws<MonitorException>(() => setup.Engine.SetLimit(Limit())).Message);
        Assert.Empty(setup.Engine.View().Limits);

        Directory.Delete(setup.StatePath + ".new");
        setup.Engine.SetLimit(Limit());
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        await setup.PassMinutesAsync(1);
        await TestSetup.Eventually(() => setup.Engine.View().ValueAlarms.Count == 1);
        Directory.CreateDirectory(setup.StatePath + ".new");
        foreach (var change in new Action[] { () => setup.Engine.SetLimit(Limit(high: 400)), () => setup.Engine.RemoveLimit(5), () => setup.Engine.RemoveSensor(5) })
        {
            Assert.Contains("can't save this", Assert.Throws<MonitorException>(change).Message);
            Assert.Equal(200, Assert.Single(setup.Engine.View().Limits).High);
            Assert.Single(setup.Engine.View().Sensors);
            Assert.Null(Assert.Single(setup.Engine.View().ValueAlarms).Ended);
        }

        Directory.Delete(setup.StatePath + ".new");
        setup.Engine.RemoveLimit(5);
        Assert.Equal("the alarm was turned off", setup.Engine.View().ValueAlarms[0].EndedBecause);
    }

    [Fact(DisplayName = "INV-166: A file that can't be read now is read later, before the next ones, and its samples count once")]
    public async Task A_locked_file_is_read_later()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit(after: 60));
        var from = setup.Time.GetUtcNow();
        setup.Board.Volts = (input, at) => input == 5 && at >= from.AddMinutes(10) && at < from.AddMinutes(20) ? 3 : 1;
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(61);
        Assert.Single(setup.Engine.View().ValueAlarms);

        // As if nobody had read the first file yet.
        var list = Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "value-alarms.json");
        File.Delete(list);
        var file = setup.Library.PathOf(setup.Library.List().MinBy(r => r.SamplesFrom)!.Name);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            setup.Restart();
            await setup.PassMinutesAsync(3);
            Assert.Empty(setup.Engine.View().ValueAlarms);
            Assert.False(File.Exists(list));
        }

        await setup.PassMinutesAsync(2);
        var alarm = Assert.Single(setup.Engine.View().ValueAlarms);
        Assert.InRange((alarm.Ended!.Value - from).TotalMinutes, 19.9, 20.1);

        // As if the monitor had ended before it could write that it has read the file.
        var saved = PrivateFile.Read<SavedAlarms>(list)!;
        Assert.NotEmpty(saved.ReadFiles);
        PrivateFile.Write(list, saved with { ReadFiles = [] });
        setup.Restart();
        await setup.PassMinutesAsync(2);
        Assert.NotEmpty(PrivateFile.Read<SavedAlarms>(list)!.ReadFiles);
        Assert.Equal(alarm.Id, Assert.Single(setup.Engine.View().ValueAlarms).Id);
    }

    [Fact(DisplayName = "INV-164: An alarm that is turned off while a file is read does not open again")]
    public async Task An_alarm_that_is_off_does_not_open_again()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit(low: 50, after: 60));
        var from = setup.Time.GetUtcNow();
        setup.Board.Volts = (input, at) => input != 5 ? 1 : at >= from.AddMinutes(30) ? 0.1 : at >= from.AddMinutes(10) && at < from.AddMinutes(20) ? 3 : 1;
        var note = setup.Engine.Alarms.Note;
        setup.Engine.Alarms.Note = (text, isProblem) =>
        {
            note(text, isProblem);
            setup.Engine.RemoveLimit(5);
        };
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(61);

        var alarm = Assert.Single(setup.Engine.View().ValueAlarms);
        Assert.Equal((AlarmSide.High, "the alarm was turned off"), (alarm.Side, alarm.EndedBecause));
    }

    [Fact(DisplayName = "INV-166: A file that can't be read for an hour no longer holds the others up, and the owner is told")]
    public async Task A_file_that_stays_locked_holds_nothing_up_for_long()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        setup.Engine.SetSensor(Oven());
        setup.Engine.SetLimit(Limit(after: 60));
        var from = setup.Time.GetUtcNow();
        setup.Board.Volts = (input, at) => input == 5 && at >= from.AddMinutes(70) && at < from.AddMinutes(80) ? 3 : 1;
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(61);
        var list = Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "value-alarms.json");
        File.Delete(list);
        var name = setup.Library.List().MinBy(r => r.SamplesFrom)!.Name;
        using (File.Open(setup.Library.PathOf(name), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            setup.Restart();
            await setup.PassMinutesAsync(66);
            Assert.Single(setup.Engine.View().ValueAlarms);
            Assert.Single(setup.Engine.View().Events, e => e.IsProblem && e.Text.StartsWith($"{name} can't be read for alarms.", StringComparison.Ordinal));
        }
    }

    [Fact(DisplayName = "INV-165: No word in the table is a formula for a spreadsheet, and numbers stay numbers")]
    public void No_word_is_a_formula()
    {
        using var bench = new Bench { Sensor = Oven() with { Unit = "=1+1" }, Limit = Limit(low: -10, high: null) };
        bench.Feed(5, -0.5);
        Assert.Contains(",AI5,Oven 2,'=1+1,below,-10,-50,", bench.Book.ToCsv());
    }

    [Fact(DisplayName = "INV-165: An unreadable list is kept, and the owner is told")]
    public async Task An_unreadable_list_is_kept()
    {
        await using var setup = new TestSetup();
        await setup.ConnectAsync();
        var path = Path.Combine(Path.GetDirectoryName(setup.StatePath)!, "value-alarms.json");
        await File.WriteAllTextAsync(path, "{ not");
        setup.Restart();
        Assert.Equal("{ not", await File.ReadAllTextAsync(path + ".unreadable"));
        Assert.Contains("list of alarms", setup.Engine.View().Events[0].Text);
    }
}
