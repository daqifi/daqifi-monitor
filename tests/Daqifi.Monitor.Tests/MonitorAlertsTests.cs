using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Web;

namespace Daqifi.Monitor.Tests;

public sealed class MonitorAlertsTests
{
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

    [Fact(DisplayName = "INV-008, INV-059: A recording that can't go on because of this computer is a problem on the page and an alert")]
    public async Task A_recording_that_this_computer_keeps_from_going_on_is_reported()
    {
        await using var setup = new TestSetup(isUsb: true);
        var folder = Directory.CreateTempSubdirectory("monitor-alerts-");
        var messages = new Messages();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan() with { WithoutCard = true }, default);
        await setup.PassMinutesAsync(1);
        var alerts = new MonitorAlerts(Path.Combine(folder.FullName, "alarms.json"), setup.Engine, messages, setup.Time);
        async Task PassAsync(int minutes)
        {
            for (var i = 0; i < minutes; i++)
            {
                await setup.PassAsync(TimeSpan.FromMinutes(1));
                await alerts.WatchAsync(default);
            }
        }

        // The file can't come to its place, as on a full disk.
        var inTheWay = setup.Library.PathOf(setup.Engine.View().Current!.Name);
        Directory.CreateDirectory(inTheWay);
        await setup.CutConnectionAsync();
        await PassAsync(2);
        Assert.NotNull(setup.Engine.View().Problem);
        Assert.Empty(messages.Sent);
        await PassAsync(15);
        Assert.Single(messages.Sent);

        Directory.Delete(inTheWay);
        await PassAsync(2);
        Assert.Null(setup.Engine.View().Problem);
        Assert.Contains("all is well", messages.Sent[1]);
        Assert.Single(setup.Library.List());
        folder.Delete(recursive: true);
    }

    [Theory(DisplayName = "INV-079: A clock that goes back, before the trouble or during it, does not hold back an alert")]
    [InlineData(0)]
    [InlineData(5)]
    public async Task A_clock_that_goes_back_does_not_hold_back_an_alert(int minutesOfTrouble)
    {
        await using var setup = new TestSetup();
        var folder = Directory.CreateTempSubdirectory("monitor-alerts-");
        var messages = new Messages();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        await setup.PassMinutesAsync(1);
        var alerts = new MonitorAlerts(Path.Combine(folder.FullName, "alarms.json"), setup.Engine, messages, setup.Time);
        async Task PassAsync(int minutes)
        {
            for (var i = 0; i < minutes; i++)
            {
                await setup.PassAsync(TimeSpan.FromMinutes(1));
                await alerts.WatchAsync(default);
            }
        }

        setup.Opening = () => throw new BoardUnreachableException("No answer.");
        setup.Board.CutConnection();
        await PassAsync(minutesOfTrouble);
        setup.Time.Off = TimeSpan.FromDays(-20);
        await PassAsync(14);
        Assert.Empty(messages.Sent);
        await PassAsync(3);
        Assert.Contains("no contact with the board", Assert.Single(messages.Sent));
        folder.Delete(recursive: true);
    }

    [Fact(DisplayName = "INV-151: A disk with less room than the recording needs for a day is reported at once, and when it has room again")]
    public async Task A_disk_that_is_nearly_full_is_reported_a_day_before()
    {
        await using var setup = new TestSetup();
        var folder = Directory.CreateTempSubdirectory("monitor-alerts-");
        var messages = new Messages();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        var alerts = new MonitorAlerts(Path.Combine(folder.FullName, "alarms.json"), setup.Engine, messages, setup.Time);
        async Task LookAsync(long free)
        {
            setup.FreeSpace = free;
            await setup.PassAsync(TimeSpan.FromMinutes(1));
            await alerts.WatchAsync(default);
        }

        // 2 inputs at 10 Hz need up to 12.1 MB a day, and 20 MB stay free.
        await LookAsync(34_000_000);
        Assert.Empty(messages.Sent);
        await LookAsync(31_000_000);
        await LookAsync(30_000_000);
        Assert.Contains("31.0 MB free. This recording needs up to 12.1 MB a day", Assert.Single(messages.Sent));
        Assert.Contains("31.0 MB free", alerts.Told);
        await LookAsync(500_000_000);
        Assert.Null(alerts.Told);
        Assert.Contains("room again", messages.Sent[1]);
        Assert.Equal(2, messages.Sent.Count);
        folder.Delete(recursive: true);
    }

    [Fact(DisplayName = "INV-079: A failed card is reported at the look that finds it, once, and once when it is good")]
    public async Task A_failed_card_is_reported_at_once()
    {
        await using var setup = new TestSetup(isUsb: true);
        var folder = Directory.CreateTempSubdirectory("monitor-alerts-");
        var messages = new Messages();
        await setup.ConnectAsync();
        await setup.Engine.StartAsync(TestSetup.Plan(), default);
        var alerts = Alerts();
        async Task PassAsync(int minutes)
        {
            for (var i = 0; i < minutes; i++)
            {
                await setup.PassMinutesAsync(1);
                await alerts.WatchAsync(default);
            }
        }

        MonitorAlerts Alerts() => new(Path.Combine(folder.FullName, "alarms.json"), setup.Engine, messages, setup.Time);

        await PassAsync(10);
        Assert.Empty(messages.Sent);
        setup.Board.LoseCard();
        await PassAsync(1);
        Assert.Contains("switched its SD card off", Assert.Single(messages.Sent));

        // A restart of the monitor sends no second one.
        alerts = Alerts();
        await PassAsync(5);
        Assert.Single(messages.Sent);

        // A trouble with the board is another one, also while the card is not proven yet.
        await setup.Board.GoOfflineAsync();
        await PassAsync(16);
        Assert.Contains("no contact", messages.Sent[1]);
        setup.Board.ComeBack();
        await PassAsync(40);
        Assert.Equal(4, messages.Sent.Count);
        Assert.Contains("all is well", messages.Sent[2]);
        Assert.Contains("card takes all data again", messages.Sent[3]);
        folder.Delete(recursive: true);
    }

    [Fact(DisplayName = "INV-079: An address is kept only if a test message reached it")]
    public async Task An_address_is_kept_only_if_a_test_message_reached_it()
    {
        var folder = Directory.CreateTempSubdirectory("monitor-alerts-");
        var options = new MonitorOptions { DataFolder = folder.FullName };
        var messages = new Messages { Fails = true };
        Task SetUpAsync(string address) => MonitorAlerts.SetUpAsync(options, new StringReader(address + "\n"), TextWriter.Null, messages);

        await Assert.ThrowsAsync<MonitorException>(() => SetUpAsync("http://example.com/hook"));
        await Assert.ThrowsAsync<MonitorException>(() => SetUpAsync("https://example.com/hook"));
        Assert.False(File.Exists(MonitorAlerts.SettingsPath(options)));

        messages.Fails = false;
        await SetUpAsync("https://example.com/hook");
        Assert.True(File.Exists(MonitorAlerts.SettingsPath(options)));
        Assert.Single(messages.Sent);
        folder.Delete(recursive: true);
    }
}
