using System.Globalization;
using Daqifi.Monitor.Web;

namespace Daqifi.Monitor;

public sealed record MonitorOptions
{
    public const string Help = """
        DAQiFi Monitor: records on a DAQiFi board, and brings the recordings to this computer.

          --port <number>    The page is at http://localhost:<number> (8787)
          --data <folder>    Where recordings and settings are kept ("DAQiFi Monitor" in your home folder)
          --demo             Use a simulated board and a folder of its own

        A board that connects by itself (needs new firmware):

          --door-setup       Make a key, and show what to send to the board over USB
          --door <number>    Wait for the board on this port, beside the page. Only this computer can reach the
                             port. Put a proxy with HTTPS in front.

        The web version, on a server:

          --web-setup        Ask for a password, and show the key for the monitor
          --web              Show what a monitor sends here (http://localhost:8788)
          --name <name>      The public name of the server, for example monitor.example.com. With it, other
                             computers can connect. Put a proxy with HTTPS in front.
          --link <address>   On the computer of the monitor: ask for the key, and send to this address from now on

          --help             Show this text
        """;

    public const int MonitorPort = 8787;
    public const int WebPort = 8788;

    public int? Port { get; init; }
    public string? DataFolder { get; init; }
    public bool Demo { get; init; }
    public bool DoorSetup { get; init; }
    public int? Door { get; init; }
    public bool Web { get; init; }
    public bool WebSetup { get; init; }
    public string? PublicName { get; init; }
    public string? LinkTo { get; init; }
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
                case "--door-setup":
                    options = options with { DoorSetup = true };
                    break;
                case "--door" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var door) && door is >= 0 and <= 65535:
                    options = options with { Door = door };
                    i++;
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

        if (options.PublicName is not null && !options.Web)
        {
            fault = $"\"--name\" belongs to \"--web\".\n\n{Help}";
            return null;
        }

        if (options.Web && options.Door is not null)
        {
            fault = $"\"--door\" belongs to the monitor, and \"--web\" only shows.\n\n{Help}";
            return null;
        }

        return options;
    }

    /// <summary>The web version has a folder of its own, so that it can also run beside a monitor.</summary>
    public string Folder => DataFolder ?? (Demo
        ? Path.Combine(Path.GetTempPath(), "daqifi-monitor-demo")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Web || WebSetup ? "DAQiFi Monitor Web" : "DAQiFi Monitor"));
}
