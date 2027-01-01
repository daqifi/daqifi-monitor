using System.Globalization;
using System.Text.RegularExpressions;

namespace Daqifi.Monitor.Recordings;

/// <summary>How a voltage becomes the value of a sensor. Texts and not an enum: a file from a newer version has to stay readable.</summary>
public static class SensorKind
{
    /// <summary>Only a name. The value is the voltage.</summary>
    public const string Voltage = "voltage";

    /// <summary>A straight line through two points that the owner knows or measured.</summary>
    public const string TwoPoints = "twoPoints";

    /// <summary>A transmitter with 4 to 20 mA, and a resistor from the input to GND.</summary>
    public const string CurrentLoop = "currentLoop";

    /// <summary>An NTC thermistor from the input to GND, and a fixed resistor to the supply.</summary>
    public const string ThermistorToGround = "thermistorToGround";

    /// <summary>An NTC thermistor from the input to the supply, and a fixed resistor to GND.</summary>
    public const string ThermistorToSupply = "thermistorToSupply";
}

/// <summary>What is connected to an analog input. Only the numbers of its kind are there.</summary>
public sealed partial record Sensor
{
    private const double ZeroCelsius = 273.15;

    public required int Input { get; init; }
    public required string Name { get; init; }
    public required string Unit { get; init; }
    public string Kind { get; init; } = SensorKind.Voltage;

    /// <summary>When the owner last compared it with something known. Null: not told.</summary>
    public DateOnly? CalibratedOn { get; init; }

    public double? VoltsA { get; init; }
    public double? ValueA { get; init; }
    public double? VoltsB { get; init; }
    public double? ValueB { get; init; }

    /// <summary>The resistor beside the sensor, in ohms.</summary>
    public double? Resistor { get; init; }

    public double? ValueAt4 { get; init; }
    public double? ValueAt20 { get; init; }

    /// <summary>The resistance of the thermistor at 25 °C, in ohms.</summary>
    public double? R25 { get; init; }

    public double? Beta { get; init; }
    public double? Supply { get; init; }

    /// <summary>The resistance of the input itself to GND. The monitor fills it in from the board at the start of a file. Null: it does not count.</summary>
    public double? InputLoad { get; init; }

    /// <summary>The name of its column in a table, and of its field in a database.</summary>
    public string Title() => $"{Name} ({Unit})";

    /// <summary>The setup in words, for the owner and for everyone who reads the recording later.</summary>
    public string Text => SetupText() + (CalibratedOn is { } day ? string.Create(CultureInfo.InvariantCulture, $", calibrated on {day:yyyy-MM-dd}") : "");

    /// <summary>The value for a voltage. Null: the sensor can't give this voltage, for example because a wire is broken.</summary>
    public double? ToValue(double volts)
    {
        var value = Kind switch
        {
            SensorKind.Voltage => volts,
            SensorKind.TwoPoints => Line(volts, VoltsA, ValueA, VoltsB, ValueB),
            SensorKind.CurrentLoop => Line(volts, WithLoad(Resistor) * 0.004, ValueAt4, WithLoad(Resistor) * 0.020, ValueAt20),

            // The load of the input is beside the thermistor and takes a part of the current.
            SensorKind.ThermistorToGround => Temperature(Resistor / R25 * volts / (Supply - (volts * (1 + (Resistor / (InputLoad ?? double.PositiveInfinity)))))),
            SensorKind.ThermistorToSupply => Temperature(WithLoad(Resistor) / R25 * (Supply - volts) / volts),
            _ => null,
        };
        return value is { } number && double.IsFinite(number) ? number : null;
    }

    /// <summary>What is wrong with the setup, or null.</summary>
    public string? FindFault(int analogChannels) => this switch
    {
        _ when Input < 0 || Input >= analogChannels => $"The board has the inputs AI0 to AI{analogChannels - 1}.",
        _ when Name is not { Length: > 0 and <= 40 } || Name.Any(char.IsControl) => "Give the sensor a name of 40 characters at most.",
        _ when !char.IsLetterOrDigit(Name[0]) => "Begin the name with a letter or a digit.",
        _ when InputName().IsMatch(Name) => "A name like AI3 or DIO3 is that of an input. Choose another one.",
        _ when Unit is not { Length: > 0 and <= 12 } || Unit.Any(char.IsControl) => "Give a unit of 12 characters at most, for example bar.",
        { Kind: SensorKind.Voltage } => Unit == "V" ? null : "Without a conversion, the unit is V.",
        { Kind: SensorKind.TwoPoints } => !AllThere(VoltsA, ValueA, VoltsB, ValueB) ? "Give two voltages and the value of each."
            : VoltsA == VoltsB ? "The two voltages must be different."
            : ValueA == ValueB ? "The two values must be different." : null,
        { Kind: SensorKind.CurrentLoop } => !AllThere(Resistor, ValueAt4, ValueAt20) ? "Give the resistor and the values at 4 mA and at 20 mA."
            : !(Resistor > 0) ? "The resistor must be more than 0 Ω."
            : ValueAt4 == ValueAt20 ? "The two values must be different." : null,
        { Kind: SensorKind.ThermistorToGround or SensorKind.ThermistorToSupply } =>
            !AllThere(R25, Beta, Resistor, Supply) ? "Give R25, Beta, the fixed resistor and the supply."
            : !(R25 > 0 && Beta > 0 && Resistor > 0 && Supply > 0) ? "R25, Beta, the fixed resistor and the supply must be more than 0."
            : Unit is not ("°C" or "°F") ? "A thermistor gives °C or °F." : null,
        _ => "The monitor does not know this kind of sensor.",
    };

    private string SetupText() => Kind switch
    {
        SensorKind.Voltage => "the voltage as it is",
        SensorKind.TwoPoints => string.Create(CultureInfo.InvariantCulture, $"{VoltsA} V is {ValueA} {Unit}, {VoltsB} V is {ValueB} {Unit}"),
        SensorKind.CurrentLoop => string.Create(
            CultureInfo.InvariantCulture, $"4 mA is {ValueAt4} {Unit}, 20 mA is {ValueAt20} {Unit}, through {Resistor} Ω"),
        SensorKind.ThermistorToGround or SensorKind.ThermistorToSupply => string.Create(
            CultureInfo.InvariantCulture,
            $"NTC thermistor to {(Kind == SensorKind.ThermistorToGround ? "GND" : "the supply")}, R25 {R25} Ω, Beta {Beta} K, with {Resistor} Ω at {Supply} V"),
        _ => "set up by a newer version of the monitor",
    };

    private static bool AllThere(params double?[] numbers) => numbers.All(n => n is { } number && double.IsFinite(number));

    private static double? Line(double x, double? x1, double? y1, double? x2, double? y2) => y1 + ((x - x1) / (x2 - x1) * (y2 - y1));

    private double? WithLoad(double? resistor) => resistor / (1 + (resistor / (InputLoad ?? double.PositiveInfinity)));

    /// <summary>The Beta formula.</summary>
    /// <param name="ratio">The resistance of the thermistor over the one at 25 °C.</param>
    private double? Temperature(double? ratio)
    {
        var kelvin = ratio > 0 ? 1 / ((1 / (ZeroCelsius + 25)) + (Math.Log(ratio.Value) / Beta)) : null;
        if (kelvin is not > 0)
        {
            return null;
        }

        var celsius = kelvin - ZeroCelsius;
        return Unit == "°F" ? (celsius * 9 / 5) + 32 : celsius;
    }

    [GeneratedRegex(@"^(AI|DIO)\s*\d*$", RegexOptions.IgnoreCase)]
    private static partial Regex InputName();
}
