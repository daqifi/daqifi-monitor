using System.Globalization;
using Daqifi.Monitor.Web;

namespace Daqifi.Monitor;

public sealed record MonitorOptions
{
    public const string Help = """
        DAQiFi Monitor: records on a DAQiFi board, and brings the recordings to this computer.

          --port <number>    The page is at http://localhost:<number> (8787, or 8790 with --demo)
          --data <folder>    Where recordings and settings are kept ("DAQiFi Monitor" in your home folder)
          --alerts           Ask for a webhook address, for example of Slack, and send a message there when
                             a recording is in trouble
          --influx           Ask for an InfluxDB, and send the samples of each finished recording there
          --mqtt             Ask for an MQTT broker, for example of Home Assistant, and send the state of the
                             boards there
          --demo             Use a simulated board and a folder of its own

        The web version, on a server:

          --web-setup        Ask for a password, and show the key for the monitor
          --web              Show what a monitor sends here (http://localhost:8788)
          --name <name>      The public name of the server, for example monitor.example.com. With it, other
                             computers can connect. Put a proxy with HTTPS in front.
          --link <address>   On the computer of the monitor: ask for the key, and send to this address from now on

          --no-search        Never look for boards. Other programs use the USB ports here
          --version          Show the version
          --help             Show this text
        """;

    public const int MonitorPort = 8787;
    public const int WebPort = 8788;

    /// <summary>Another one, so that the demo runs beside an installed monitor.</summary>
    public const int DemoPort = 8790;

    public static string Version { get; } = typeof(MonitorOptions).Assembly.GetName().Version!.ToString(3);

    public int? Port { get; init; }
    public string? DataFolder { get; init; }
    public bool Demo { get; init; }
    public bool AlertSetup { get; init; }
    public bool InfluxSetup { get; init; }
    public bool MqttSetup { get; init; }
    public bool Web { get; init; }
    public bool WebSetup { get; init; }
    public string? PublicName { get; init; }
    public string? LinkTo { get; init; }
    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }

    /// <summary>A search opens each USB port, also one that another program needs.</summary>
    public bool NoSearch { get; init; }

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
                case "--no-search":
                    options = options with { NoSearch = true };
                    break;
                case "--version":
                    options = options with { ShowVersion = true };
                    break;
                case "--demo":
                    options = options with { Demo = true };
                    break;
                case "--alerts":
                    options = options with { AlertSetup = true };
                    break;
                case "--influx":
                    options = options with { InfluxSetup = true };
                    break;
                case "--mqtt":
                    options = options with { MqttSetup = true };
                    break;
                case "--web":
                    options = options with { Web = true };
                    break;
                case "--web-setup":
                    options = options with { WebSetup = true };
                    break;
                case "--name" when value is not null && Uri.CheckHostName(value) is not UriHostNameType.Unknown:
                    options = options with { PublicName = value };
                    i++;
                    break;
                case "--link" when value is not null && WebAddress.IsSafe(value):
                    options = options with { LinkTo = value };
                    i++;
                    break;
                case "--data" when !string.IsNullOrWhiteSpace(value):
                    // A file is sent by its full path only.
                    options = options with { DataFolder = Path.GetFullPath(value) };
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

        if (options.PublicName is not null && !options.Web)
        {
            fault = $"\"--name\" belongs to \"--web\".\n\n{Help}";
            return null;
        }

        return options;
    }

    /// <summary>The web version has a folder of its own, so that it can also run beside a monitor.</summary>
    public string Folder => DataFolder ?? (Demo
        ? Path.Combine(Path.GetTempPath(), "daqifi-monitor-demo")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Web || WebSetup ? "DAQiFi Monitor Web" : "DAQiFi Monitor"));
}
