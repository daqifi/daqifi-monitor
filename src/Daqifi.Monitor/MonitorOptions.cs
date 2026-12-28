using System.Globalization;

namespace Daqifi.Monitor;

public sealed record MonitorOptions
{
    public const string Help = """
        DAQiFi Monitor: records on a DAQiFi board, and brings the recordings to this computer.

          --port <number>    The page is at http://localhost:<number> (8787)
          --data <folder>    Where recordings and settings are kept ("DAQiFi Monitor" in your home folder)
          --demo             Use a simulated board and a folder of its own
          --help             Show this text
        """;

    public int Port { get; init; } = 8787;
    public string? DataFolder { get; init; }
    public bool Demo { get; init; }
    public bool ShowHelp { get; init; }

    public static MonitorOptions? Parse(IReadOnlyList<string> args, out string? fault)
    {
        var options = new MonitorOptions();
        fault = null;
        for (var i = 0; i < args.Count; i++)
        {
            var value = i + 1 < args.Count ? args[i + 1] : null;
            switch (args[i])
            {
                case "--help" or "-h":
                    options = options with { ShowHelp = true };
                    break;
                case "--demo":
                    options = options with { Demo = true };
                    break;
                case "--data" when value is not null:
                    options = options with { DataFolder = value };
                    i++;
                    break;
                case "--port" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 0 and <= 65535:
                    options = options with { Port = port };
                    i++;
                    break;
                default:
                    fault = $"\"{args[i]}\" is not an option, or its value is missing.\n\n{Help}";
                    return null;
            }
        }

        return options;
    }
}
