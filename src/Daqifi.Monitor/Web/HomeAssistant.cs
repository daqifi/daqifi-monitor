using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Daqifi.Monitor.Web;

/// <summary>Describes a board for Home Assistant, which then shows it without any setup of its own.</summary>
internal static class HomeAssistant
{
    /// <summary>A board has at most so many. One that had more inputs before can be at the same address, so the others are taken out.</summary>
    private const int AllAnalog = 32;
    private const int AllDigital = 32;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>One message for a whole board, as Home Assistant takes it since 2024.11.</summary>
    public static string Describe(MqttSettings settings, Station station, MonitorView view, IReadOnlyList<string> inputs)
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

        // A part with nothing but its platform takes an input out of Home Assistant.
        void TakeOut(string key, string platform) => components[key] = new { platform };

        AddYesNo("online", "Contact", "value_json.online", "connectivity", category: "diagnostic");
        AddYesNo("recording", "Recording", "value_json.recording", "running", "value_json.recording is not none");
        AddYesNo("trouble", "Trouble", "value_json.trouble", "problem");
        Add("trouble_text", "sensor", "Trouble text", "{{ (value_json.trouble or 'none')[:255] }}");
        Add("battery", "sensor", "Battery", "{{ value_json.battery }}", "battery", "%", "measurement", "value_json.battery is not none");
        Add("card_free", "sensor", "Free space on the SD card", "{{ value_json.cardFree }}", "data_size", "B", "measurement", "value_json.cardFree is not none");
        Add("next_collection", "sensor", "Next collection", "{{ value_json.nextCollection }}", "timestamp", availableIf: "value_json.nextCollection is not none");

        for (var i = 0; i < AllAnalog; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"AI{i}");
            var key = name.ToLowerInvariant();
            var isKnown = inputs.Contains(name);
            if (isKnown)
            {
                Add(key, "sensor", name, $"{{{{ value_json.{name} }}}}", "voltage", "V", "measurement", "value_json.live", null, topic + "/values");
            }
            else
            {
                TakeOut(key, "sensor");
            }

            if (isKnown && view.SensorsInUse.FirstOrDefault(s => s.Input == i) is { } sensor)
            {
                // "None" is what Home Assistant takes for a value that is not known.
                Add(
                    key + "_sensor", "sensor", sensor.Name, $"{{{{ (value_json.sensors | default({{}})).{name} | default('None') }}}}",
                    sensor.Unit is "°C" or "°F" or "K" ? "temperature" : null, sensor.Unit, "measurement", "value_json.live", null, topic + "/values");
            }
            else
            {
                TakeOut(key + "_sensor", "sensor");
            }
        }

        for (var i = 0; i < AllDigital; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"DIO{i}");
            var key = name.ToLowerInvariant();
            if (inputs.Contains(name))
            {
                Add(key, "binary_sensor", name, $"{{{{ 'ON' if value_json.{name} else 'OFF' }}}}", availableIf: "value_json.live", category: null, valuesTopic: topic + "/values");
            }
            else
            {
                TakeOut(key, "binary_sensor");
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
                    Sw_version = typeof(HomeAssistant).Assembly.GetName().Version!.ToString(3),
                    Support_url = "https://github.com/daqifi/daqifi-monitor",
                },
                ["components"] = components,
            },
            _json);
    }
}
