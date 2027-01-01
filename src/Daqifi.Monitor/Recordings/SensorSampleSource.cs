using System.Globalization;
using System.Runtime.CompilerServices;
using Daqifi.Core.Channel;
using Daqifi.Core.Export;

namespace Daqifi.Monitor.Recordings;

/// <summary>A recording with one more column for each sensor, right after the volts of its input.</summary>
internal sealed class SensorSampleSource : ISampleSource
{
    private readonly ISampleSource _volts;
    private readonly List<ChannelDescriptor> _channels = [];

    /// <summary>The sensor and its column, by the key of its input.</summary>
    private readonly Dictionary<string, (Sensor Sensor, ChannelDescriptor Column)> _sensors = [];

    public SensorSampleSource(ISampleSource volts, IReadOnlyList<Sensor> sensors)
    {
        _volts = volts;
        foreach (var channel in volts.Channels)
        {
            _channels.Add(channel);

            // Raw numbers are no volts, so no sensor can be known from them.
            if (volts.ValueUnit == "V"
                && sensors.FirstOrDefault(s => channel.ChannelName == string.Create(CultureInfo.InvariantCulture, $"AI{s.Input}")) is { } sensor)
            {
                var column = new ChannelDescriptor(channel.DeviceName, channel.DeviceSerialNumber, sensor.Title(), ChannelType.Analog);
                _channels.Add(column);
                _sensors[channel.Key] = (sensor, column);
            }
        }
    }

    public IReadOnlyList<ChannelDescriptor> Channels => _channels;

    public string? ValueUnit => _volts.ValueUnit;

    public IEnumerable<string> Titles => _sensors.Values.Select(s => s.Column.ChannelName);

    /// <summary>The title of a column that is a sensor, or null.</summary>
    public string? TitleOf(ChannelDescriptor channel) => Titles.FirstOrDefault(t => t == channel.ChannelName);

    public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<long?>(null);

    public async IAsyncEnumerable<SampleRow> StreamSamplesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var row in _volts.StreamSamplesAsync(cancellationToken))
        {
            yield return row;
            if (_sensors.TryGetValue(row.ChannelKey, out var here) && here.Sensor.ToValue(row.Value) is { } value)
            {
                yield return row with { ChannelKey = here.Column.Key, Value = value };
            }
        }
    }
}
