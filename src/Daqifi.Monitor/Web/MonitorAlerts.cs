namespace Daqifi.Monitor.Web;

public sealed record AlertSettings(string Address);

/// <summary>
/// The alerts of the monitor itself, for an owner without a web version. It can't tell that its own computer has no
/// power or no internet: only the web version sees that.
/// </summary>
public sealed class MonitorAlerts
{
    private readonly MonitorEngine _engine;
    private readonly TimeProvider _time;
    private readonly Alarms _alarms;
    private AlarmStates _states;

    public MonitorAlerts(string statePath, MonitorEngine engine, IAlertSender alerts, TimeProvider time, Func<string?>? name = null)
    {
        (_engine, _time) = (engine, time);
        try
        {
            _states = PrivateFile.Read<AlarmStates>(statePath) ?? new AlarmStates();
        }
        catch (System.Text.Json.JsonException)
        {
            _states = new AlarmStates();
        }

        _alarms = new Alarms(alerts, time, name ?? (() => null), () => _states, s => PrivateFile.Write(statePath, _states = s));
    }

    public static string SettingsPath(MonitorOptions options) => Path.Combine(options.Folder, "alerts.json");

    public Task WatchAsync(CancellationToken ct)
    {
        var view = _engine.View();
        return _alarms.WatchAsync(
            Trouble.WithRecording(view, _states.Recording.Since, _time.GetUtcNow()), Trouble.WithCard(view), isStopped: view.Plan is null, ct);
    }

    /// <summary>Asks for the address, tries it with a message, and keeps it.</summary>
    public static async Task SetUpAsync(MonitorOptions options, TextReader input, TextWriter output, IAlertSender? sender = null)
    {
        output.Write("Address for alerts, for example a Slack webhook (empty for none): ");
        var address = input.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(address))
        {
            File.Delete(SettingsPath(options));
            output.WriteLine("\nFrom its next start, the monitor sends no alerts.");
            return;
        }

        if (!WebAddress.IsSafe(address))
        {
            throw new MonitorException("The address for alerts has to start with https://.");
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            await (sender ?? new WebhookAlertSender(address, http, Microsoft.Extensions.Logging.Abstractions.NullLogger<WebhookAlertSender>.Instance))
                .SendAsync("DAQiFi Monitor: this is a test. Alerts about a recording come here.", CancellationToken.None);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            throw new MonitorException($"The test message did not go out, so the address is not kept. {e.Message}");
        }

        PrivateFile.Write(SettingsPath(options), new AlertSettings(address));
        output.WriteLine("\nA test message is on its way. From its next start, the monitor sends its alerts there.");
    }
}
