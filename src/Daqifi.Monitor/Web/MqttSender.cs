using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MQTTnet;
using MQTTnet.Protocol;

namespace Daqifi.Monitor.Web;

/// <param name="Host">The broker, or null if none is set up.</param>
/// <param name="Problem">Why nothing can be sent now, or null.</param>
public sealed record MqttView(string? Host, bool IsConnected, string? Problem);

/// <summary>What the broker has of a board. What is not known now is null.</summary>
/// <param name="Online">Whether the monitor reached the board at its last look.</param>
/// <param name="Wanted">Whether the owner has started a recording and not stopped it.</param>
/// <param name="Live">Whether the inputs are in the topic "values" now.</param>
/// <param name="Trouble">What the owner was told and is not over.</param>
public sealed record MqttBoard(
    string Name, bool Online, DateTimeOffset? LastContact, bool Wanted, bool? Recording, bool Live, int? Battery, long? Samples,
    long? LostSamples, bool CardTrouble, long? CardFree, DateTimeOffset? LastCollection, DateTimeOffset? NextCollection, string? Trouble);

/// <summary>The inputs that Home Assistant knows of a board.</summary>
public sealed record MqttInputs(IReadOnlyList<string> Names);

/// <summary>
/// Sends the state of the boards to an MQTT broker, and describes them for Home Assistant. It only sends, so no message
/// can change anything here.
/// </summary>
public sealed class MqttSender(string path, Fleet fleet, TimeProvider time, ILogger<MqttSender> log) : BackgroundService
{
    private const int AllAnalog = 16;
    private const int AllDigital = 16;

    private static readonly TimeSpan _stateAtLeast = TimeSpan.FromMinutes(1);

    // Null is in the message too, so that a template of Home Assistant finds each name.
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions _short = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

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
                await SendAsync(client, settings.StatusTopic, "", true, ct);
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
            await SendAsync(client, settings.StatusTopic, "online", true, ct);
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
        if (known is not null && Describe(settings, station, view, known) is var description && _described.GetValueOrDefault(station.Id) != description)
        {
            await SendAsync(client, settings.DiscoveryTopic(station.Id), description, true, ct);
            _described[station.Id] = description;
        }

        var topic = settings.BoardTopic(station.Id);
        var state = JsonSerializer.Serialize(StateOf(station, view), _json);
        var now = time.GetUtcNow();
        if (!_states.TryGetValue(station.Id, out var sent) || sent.State != state || (now - sent.At).Duration() >= _stateAtLeast)
        {
            await SendAsync(client, topic, state, true, ct);
            _states[station.Id] = (state, now);
        }

        if (values is not null)
        {
            // Not kept by the broker: who comes later must not take it for a new one.
            await SendAsync(client, topic + "/values", JsonSerializer.Serialize(values, _json), false, ct);
        }
    }

    /// <summary>The rules are those of <see cref="ValuesText"/>.</summary>
    private static MqttBoard StateOf(Station station, MonitorView view)
    {
        var now = view.Online ? view.Board : null;
        var records = now is not null && view.Current is { IsInDoubt: false } && now.Recording;
        return new MqttBoard(
            station.Name,
            view.Online,
            view.LastSeenAt,
            view.Plan is not null,
            now is null ? null : records,
            view.Values is not null,
            now is { IsOld: false } ? now.BatteryPercent : null,
            records ? view.LiveRows ?? view.Counters?.Samples : null,
            records ? view.Counters?.LostSamples : null,
            view.CardTrouble is not null,
            now is null ? null : view.Space?.Free,
            view.LastCollectedAt,
            view.NextCollectionAt,
            station.Alerts.Told);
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

    private static int OrderOf(string input) => input[0] == 'A'
        ? int.Parse(input.AsSpan(2), CultureInfo.InvariantCulture)
        : 1000 + int.Parse(input.AsSpan(3), CultureInfo.InvariantCulture);

    /// <summary>One message for a whole board, as Home Assistant takes it since 2024.11.</summary>
    private static string Describe(MqttSettings settings, Station station, MonitorView view, IReadOnlyList<string> inputs)
    {
        var id = string.Create(CultureInfo.InvariantCulture, $"daqifi_{settings.Id}_{station.Id}");
        var topic = settings.BoardTopic(station.Id);
        var monitorRuns = new Dictionary<string, object> { ["topic"] = settings.StatusTopic };
        var components = new Dictionary<string, object>();

        void Add(string key, string platform, string name, string template, string? deviceClass = null, string? unit = null, string? stateClass = null, string? availableIf = null, string? category = "diagnostic", string? valuesTopic = null)
        {
            var component = new Dictionary<string, object?>
            {
                ["platform"] = platform,
                ["unique_id"] = $"{id}_{key}",
                ["name"] = name,
                ["state_topic"] = valuesTopic ?? topic,
                ["value_template"] = template,
                ["device_class"] = deviceClass,
                ["unit_of_measurement"] = unit,
                ["state_class"] = stateClass,
                ["entity_category"] = category,
                ["availability_mode"] = "all",
                ["availability"] = availableIf is null
                    ? new object[] { monitorRuns }
                    : [monitorRuns, new Dictionary<string, object> { ["topic"] = topic, ["value_template"] = $"{{{{ 'online' if {availableIf} else 'offline' }}}}" }],
            };
            if (unit == "B")
            {
                component["suggested_unit_of_measurement"] = "GB";
                component["suggested_display_precision"] = 1;
            }
            else if (unit == "V")
            {
                component["suggested_display_precision"] = 3;
            }

            components[key] = component.Where(c => c.Value is not null).ToDictionary(c => c.Key, c => c.Value!);
        }

        void AddYesNo(string key, string name, string condition, string? deviceClass = null, string? availableIf = null, string? category = null) =>
            Add(key, "binary_sensor", name, $"{{{{ 'ON' if {condition} else 'OFF' }}}}", deviceClass, availableIf: availableIf, category: category);

        AddYesNo("online", "Contact", "value_json.online", "connectivity", category: "diagnostic");
        AddYesNo("recording", "Recording", "value_json.recording", "running", "value_json.recording is not none");
        AddYesNo("trouble", "Trouble", "value_json.trouble", "problem");
        Add("trouble_text", "sensor", "Trouble text", "{{ (value_json.trouble or 'none')[:255] }}");
        Add("battery", "sensor", "Battery", "{{ value_json.battery }}", "battery", "%", "measurement", "value_json.battery is not none");
        Add("card_free", "sensor", "Free space on the SD card", "{{ value_json.cardFree }}", "data_size", "B", "measurement", "value_json.cardFree is not none");
        Add("next_collection", "sensor", "Next collection", "{{ value_json.nextCollection }}", "timestamp", availableIf: "value_json.nextCollection is not none");

        // A part with nothing but its platform takes an input out of Home Assistant.
        for (var i = 0; i < AllAnalog + AllDigital; i++)
        {
            var isAnalog = i < AllAnalog;
            var name = string.Create(CultureInfo.InvariantCulture, $"{(isAnalog ? "AI" : "DIO")}{(isAnalog ? i : i - AllAnalog)}");
            var key = name.ToLowerInvariant();
            if (!inputs.Contains(name))
            {
                components[key] = new { platform = isAnalog ? "sensor" : "binary_sensor" };
            }
            else if (isAnalog)
            {
                Add(key, "sensor", name, $"{{{{ value_json.{name} }}}}", "voltage", "V", "measurement", "value_json.live", null, topic + "/values");
            }
            else
            {
                Add(key, "binary_sensor", name, $"{{{{ 'ON' if value_json.{name} else 'OFF' }}}}", availableIf: "value_json.live", category: null, valuesTopic: topic + "/values");
            }
        }

        return JsonSerializer.Serialize(
            new Dictionary<string, object>
            {
                ["device"] = new
                {
                    Identifiers = new[] { id },
                    station.Name,
                    Manufacturer = "DAQiFi",
                    view.Board?.Model,
                    Sw_version = view.Board?.Firmware,
                },
                ["origin"] = new
                {
                    Name = "DAQiFi Monitor",
                    Sw_version = typeof(MqttSender).Assembly.GetName().Version!.ToString(3),
                    Support_url = "https://github.com/daqifi/daqifi-monitor",
                },
                ["components"] = components,
            },
            _short);
    }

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

    /// <summary>An empty message takes what the broker kept away.</summary>
    private static async Task ForgetAsync(IMqttClient client, MqttSettings settings, int board, CancellationToken ct)
    {
        await SendAsync(client, settings.DiscoveryTopic(board), "", true, ct);
        await SendAsync(client, settings.BoardTopic(board), "", true, ct);
    }

    private static async Task SendAsync(IMqttClient client, string topic, string content, bool isKept, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await client.PublishStringAsync(topic, content, MqttQualityOfServiceLevel.AtLeastOnce, isKept, limit.Token);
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
            await SendAsync(client, settings.StatusTopic, "offline", true, patience.Token);
            await client.DisconnectAsync(cancellationToken: patience.Token);
        }
        catch (Exception)
        {
            // Without a proper end, the broker sends the last will.
        }
    }
}
