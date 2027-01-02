using Daqifi.Monitor.Recordings;
using System.Globalization;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Protocol;

namespace Daqifi.Monitor.Web;

/// <param name="Host">The broker, or null if none is set up.</param>
/// <param name="Problem">Why nothing can be sent now, or null.</param>
public sealed record MqttView(string? Host, bool IsConnected, string? Problem);

/// <summary>The inputs that Home Assistant knows of a board.</summary>
public sealed record MqttInputs(IReadOnlyList<string> Names);

/// <summary>
/// Sends the state of the boards to an MQTT broker, and describes them for Home Assistant. It only sends, so no message
/// can change anything here.
/// </summary>
public sealed class MqttSender(string path, Fleet fleet, TimeProvider time, ILogger<MqttSender> log) : BackgroundService
{
    private static readonly TimeSpan _stateAtLeast = TimeSpan.FromMinutes(1);

    // Null is in the message too, so that a template of Home Assistant finds each name.
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<int, (string State, DateTimeOffset At)> _states = [];
    private readonly Dictionary<int, string> _described = [];
    private readonly Dictionary<int, (IReadOnlyList<string> Names, bool IsKept)> _inputs = [];
    private bool _isAnnounced;
    private volatile MqttView _view = new(null, false, null);

    public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(10);

    public MqttView View => _view;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        MqttSettings? settings;
        try
        {
            settings = PrivateFile.Read<MqttSettings>(path);
            if (settings is { IsUsable: false })
            {
                throw new JsonException();
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            _view = new MqttView(null, false, "The settings for MQTT can't be read. Set it up again with --mqtt.");
            log.LogError("{Problem}", _view.Problem);
            return;
        }

        if (settings is null)
        {
            return;
        }

        _view = new MqttView(settings.Host, false, null);
        var client = new MqttClientFactory().CreateMqttClient();
        using var timer = new PeriodicTimer(Every);
        try
        {
            do
            {
                try
                {
                    await LookAsync(client, settings, stoppingToken);
                    if (settings.IsLeaving)
                    {
                        await client.DisconnectAsync(cancellationToken: stoppingToken);
                        ForgetSettings(settings);
                        _view = new MqttView(null, false, null);
                        return;
                    }

                    _view = new MqttView(settings.Host, true, null);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    var problem = e is MonitorException ? e.Message : $"The connection to {settings.Host} broke. {e.Message}";

                    // Once, and not every 10 seconds of a night without the broker.
                    if (_view.Problem is null)
                    {
                        log.LogWarning("{Problem}", problem);
                    }

                    _view = new MqttView(settings.Host, false, problem);

                    // The broker must not go on to show a state that nobody renews. The next look connects anew and sends everything again.
                    await SayGoodbyeAsync(client, settings);
                    client.Dispose();
                    client = new MqttClientFactory().CreateMqttClient();
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await SayGoodbyeAsync(client, settings);
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>The owner can have set up another broker meanwhile, with the command line. Those settings stay.</summary>
    private void ForgetSettings(MqttSettings settings)
    {
        // Moved first, so that no new file can come between the look at it and its end.
        var aside = path + ".old";
        File.Move(path, aside, overwrite: true);
        if (!IsSame(aside, settings))
        {
            try
            {
                File.Move(aside, path, overwrite: false);
                return;
            }
            catch (IOException) when (File.Exists(path))
            {
                // An even newer one is there.
            }
        }

        File.Delete(aside);
    }

    private static bool IsSame(string path, MqttSettings settings)
    {
        try
        {
            return PrivateFile.Read<MqttSettings>(path) == settings;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task LookAsync(IMqttClient client, MqttSettings settings, CancellationToken ct)
    {
        if (!client.IsConnected)
        {
            await settings.ConnectAsync(client, isTry: false, ct);

            // The broker can have lost all that it had.
            _isAnnounced = false;
            _states.Clear();
            _described.Clear();
            foreach (var board in settings.IsLeaving ? [.. fleet.Removed, .. fleet.Stations.Select(s => s.Id)] : fleet.Removed)
            {
                await ForgetAsync(client, settings, board, ct);
            }

            if (settings.IsLeaving)
            {
                await settings.SendAsync(client, settings.StatusTopic, "", true, ct);
                return;
            }
        }

        var stations = fleet.Stations;
        foreach (var gone in _states.Keys.Except(stations.Select(s => s.Id)).ToList())
        {
            await ForgetAsync(client, settings, gone, ct);
            _states.Remove(gone);
            _described.Remove(gone);
            _inputs.Remove(gone);
        }

        foreach (var station in stations)
        {
            await SendBoardAsync(client, settings, station, ct);
        }

        // Last, so that the broker never calls a state from before the connection a new one.
        if (!_isAnnounced)
        {
            await settings.SendAsync(client, settings.StatusTopic, "online", true, ct);
            _isAnnounced = true;
        }
    }

    private async Task SendBoardAsync(IMqttClient client, MqttSettings settings, Station station, CancellationToken ct)
    {
        var view = station.Engine.View();
        var values = view.Values is { } inputs ? NamesAndValues(inputs) : null;
        var known = InputsOf(station, values?.Keys);

        // The description first: Home Assistant listens to the other topics only after it.
        // Without the inputs there is none: it would take them out of Home Assistant.
        if (known is not null && HomeAssistant.Describe(settings, station, view, known) is var description && _described.GetValueOrDefault(station.Id) != description)
        {
            if (settings.HasHomeAssistant)
            {
                await settings.SendAsync(client, settings.DiscoveryTopic(station.Id), description, true, ct);
            }

            _described[station.Id] = description;
        }

        var topic = settings.BoardTopic(station.Id);
        var state = JsonSerializer.Serialize(BoardNews.Of(station, view), _json);
        var now = time.GetUtcNow();
        if (!_states.TryGetValue(station.Id, out var sent) || sent.State != state || (now - sent.At).Duration() >= _stateAtLeast)
        {
            await settings.SendAsync(client, topic, state, true, ct);
            _states[station.Id] = (state, now);
        }

        if (values is not null)
        {
            // Not kept by the broker: who comes later must not take it for a new one.
            await settings.SendAsync(client, topic + "/values", JsonSerializer.Serialize(WithSensors(values, view.Values!), _json), false, ct);
        }
    }

    private static SortedDictionary<string, object> NamesAndValues(InputValues inputs)
    {
        var values = new SortedDictionary<string, object>(Comparer<string>.Create((a, b) => OrderOf(a).CompareTo(OrderOf(b))));
        foreach (var (input, volts) in inputs.Volts.Where(v => double.IsFinite(v.Value)))
        {
            values[string.Create(CultureInfo.InvariantCulture, $"AI{input}")] = Math.Round(volts, 6);
        }

        foreach (var (isHigh, input) in inputs.Digital.Select((d, i) => (d, i)))
        {
            values[string.Create(CultureInfo.InvariantCulture, $"DIO{input}")] = isHigh;
        }

        return values;
    }

    /// <summary>The sensors stand apart from the inputs, so that what reads the volts goes on as before.</summary>
    private static Dictionary<string, object> WithSensors(SortedDictionary<string, object> values, InputValues inputs)
    {
        var all = new Dictionary<string, object>(values);
        if (inputs.Sensors.Count > 0)
        {
            all["sensors"] = inputs.Sensors.ToDictionary(
                s => string.Create(CultureInfo.InvariantCulture, $"AI{s.Sensor.Input}"), s => s.Value is { } value ? Math.Round(value, 6) : (double?)null);
        }

        return all;
    }

    private static int OrderOf(string input) => input[0] == 'A'
        ? int.Parse(input.AsSpan(2), CultureInfo.InvariantCulture)
        : 1000 + int.Parse(input.AsSpan(3), CultureInfo.InvariantCulture);

    private static string InputsPath(Station station) => Path.Combine(station.Folder, "mqtt-inputs.json");

    /// <summary>
    /// The inputs of the last live samples, or null if they can't be read now. The file only carries them over a restart,
    /// so a file that another program holds keeps nothing back.
    /// </summary>
    private IReadOnlyList<string>? InputsOf(Station station, IEnumerable<string>? live)
    {
        var path = InputsPath(station);
        try
        {
            if (!_inputs.TryGetValue(station.Id, out var inputs) && live is null)
            {
                inputs = (ReadInputs(path), true);
                _inputs[station.Id] = inputs;
            }

            if (live is not null && (inputs.Names is null || !live.SequenceEqual(inputs.Names)))
            {
                inputs = ([.. live], false);
                _inputs[station.Id] = inputs;
            }

            if (!inputs.IsKept)
            {
                PrivateFile.Write(path, new MqttInputs(inputs.Names!));
                _inputs[station.Id] = (inputs.Names!, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next look tries it again.
        }

        return _inputs.TryGetValue(station.Id, out var known) ? known.Names : null;
    }

    private static IReadOnlyList<string> ReadInputs(string path)
    {
        try
        {
            return PrivateFile.Read<MqttInputs>(path)?.Names ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>An empty message takes what the broker kept away. If the broker refuses it, the monitor tries again later.</summary>
    private static async Task ForgetAsync(IMqttClient client, MqttSettings settings, int board, CancellationToken ct)
    {
        if (settings.HasHomeAssistant)
        {
            await settings.SendAsync(client, settings.DiscoveryTopic(board), "", true, ct);
        }

        await settings.SendAsync(client, settings.BoardTopic(board), "", true, ct);
    }

    /// <summary>A broker sends the last will only if the connection breaks, and not after a proper end.</summary>
    private static async Task SayGoodbyeAsync(IMqttClient client, MqttSettings settings)
    {
        if (!client.IsConnected)
        {
            return;
        }

        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await settings.SendAsync(client, settings.StatusTopic, "offline", true, patience.Token);
            await client.DisconnectAsync(cancellationToken: patience.Token);
        }
        catch (Exception)
        {
            // Without a proper end, the broker sends the last will.
        }
    }
}
