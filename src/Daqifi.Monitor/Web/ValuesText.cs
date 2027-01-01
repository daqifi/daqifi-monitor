using System.Globalization;
using System.Text;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Web;

/// <summary>
/// The state of all boards in the text format of Prometheus. It leaves out what is not known now, and never repeats an
/// old value: Prometheus takes each answer as the state of this moment.
/// </summary>
public static class ValuesText
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    public static string Write(IEnumerable<Station> stations)
    {
        var text = new Families();
        text.Add("daqifi_monitor_info", "gauge", "The version of DAQiFi Monitor.", 1, [("version", typeof(ValuesText).Assembly.GetName().Version!.ToString(3))]);
        foreach (var station in stations)
        {
            Write(text, station);
        }

        return text.ToString();
    }

    private static void Write(Families text, Station station)
    {
        var view = station.Engine.View();
        var board = new[] { ("id", station.Id.ToString(CultureInfo.InvariantCulture)), ("board", station.Name) };
        void Gauge(string name, string help, double? value, params (string, string)[] more) => text.Add(name, "gauge", help, value, [.. board, .. more]);
        void Counter(string name, string help, double? value) => text.Add(name, "counter", help, value, board);
        void Time(string name, string help, DateTimeOffset? at) => Gauge(name, help + " In seconds since 1970.", at?.ToUnixTimeMilliseconds() / 1000.0);

        var now = view.Online ? view.Board : null;
        var current = view.Current is { IsInDoubt: false } file ? file : null;
        var records = now is not null && current is not null && now.Recording;
        Gauge("daqifi_board_online", "Whether the monitor reached the board at its last look, which is at most a minute ago.", view.Online ? 1 : 0);
        Time("daqifi_board_last_contact_timestamp_seconds", "When the monitor last reached the board.", view.LastSeenAt);
        Gauge("daqifi_board_battery_ratio", "The charge of the battery, from 0 to 1.", now is { IsOld: false } ? now.BatteryPercent / 100.0 : null);
        Gauge("daqifi_recording_wanted", "Whether the owner has started a recording and not stopped it.", view.Plan is null ? 0 : 1);
        Gauge("daqifi_recording_running", "Whether that recording runs. Missing while the board is out of reach: it can still record.", now is null ? null : records ? 1 : 0);
        Gauge("daqifi_recording_straight_to_computer", "Whether the samples come straight to the computer, without the SD card.", records ? current!.IsLive ? 1 : 0 : null);
        Time("daqifi_recording_file_start_timestamp_seconds", "When the file that is recorded now began.", records ? current!.StartedAt : null);
        Counter("daqifi_recording_samples_total", "The samples in the file that is recorded now.", records ? view.LiveRows ?? view.Counters?.Samples : null);
        Counter("daqifi_recording_lost_samples_total", "The samples that the board lost in the file that it writes to its card now.", records ? view.Counters?.LostSamples : null);
        Counter("daqifi_recording_lost_bytes_total", "The bytes that the SD card did not take in the file that is recorded now.", records ? view.Counters?.LostBytes : null);
        Gauge("daqifi_sd_card_trouble", "Whether the SD card failed and has not proved yet that it works again.", view.CardTrouble is null ? 0 : 1);
        Gauge("daqifi_sd_card_free_bytes", "The free space of the SD card, after the last collection.", now is null ? null : view.Space?.Free);
        Gauge("daqifi_sd_card_size_bytes", "The size of the SD card.", now is null ? null : view.Space?.Total);
        Time("daqifi_last_collection_timestamp_seconds", "When a file last came from the board.", view.LastCollectedAt);
        Time("daqifi_next_collection_timestamp_seconds", "When the monitor collects the file that is recorded now.", view.NextCollectionAt);

        var files = station.Library.List();
        foreach (var (state, count) in new (string, int)[]
                 {
                     ("complete", files.Count(f => f.Health?.State == HealthState.Complete)),
                     ("gaps", files.Count(f => f.Health?.State == HealthState.Gaps)),
                     ("unknown", files.Count(f => f.Health is null or { State: HealthState.Unknown })),
                 })
        {
            Gauge("daqifi_recordings", "The recordings on the computer, by what the check for gaps found.", count, ("state", state));
        }

        foreach (var (input, volts) in view.Values?.Volts ?? new Dictionary<int, double>())
        {
            Gauge("daqifi_input_volts", "The last voltage of an input. Only while the samples come straight to the computer.", volts, ("input", $"AI{input}"));
        }

        foreach (var (sensor, value) in view.Values?.Sensors ?? [])
        {
            Gauge(
                "daqifi_sensor_value", "The last value of a sensor, in its unit. Only while the samples come straight to the computer.", value,
                ("input", $"AI{sensor.Input}"), ("sensor", sensor.Name), ("unit", sensor.Unit));
        }

        foreach (var (isHigh, input) in (view.Values?.Digital ?? []).Select((d, i) => (d, i)))
        {
            Gauge("daqifi_digital_input", "The last state of a digital input. Only while the samples come straight to the computer.", isHigh ? 1 : 0, ("input", $"DIO{input}"));
        }
    }

    /// <summary>All values of one name have to stand together, also those of different boards.</summary>
    private sealed class Families
    {
        private readonly Dictionary<string, StringBuilder> _texts = [];
        private readonly List<StringBuilder> _order = [];

        public void Add(string name, string type, string help, double? value, IEnumerable<(string Name, string Value)> labels)
        {
            if (value is not { } number)
            {
                return;
            }

            if (!_texts.TryGetValue(name, out var text))
            {
                _order.Add(_texts[name] = text = new StringBuilder($"# HELP {name} {help}\n# TYPE {name} {type}\n"));
            }

            text.Append(name).Append('{').AppendJoin(',', labels.Select(l => $"{l.Name}=\"{Escape(l.Value)}\"")).Append("} ")
                .Append(number.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }

        public override string ToString() => string.Concat(_order);

        private static string Escape(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
    }
}
