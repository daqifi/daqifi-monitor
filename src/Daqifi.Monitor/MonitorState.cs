using System.Text.Json;
using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor;

/// <summary>What the user asked the board to record. It stays until the user stops it.</summary>
public sealed record RecordingPlan
{
    public required IReadOnlyList<int> Channels { get; init; }
    public bool Digital { get; init; }
    public required int RateHz { get; init; }
    public string? Label { get; init; }

    /// <summary>How often the files are collected. Null: only when the user asks.</summary>
    public int? CollectEveryMinutes { get; init; }

    /// <summary>Whether the samples come straight to this computer. The board does not use its card then.</summary>
    public bool WithoutCard { get; init; }

    /// <summary>
    /// Whether the clock may prove the recording after a restart of the computer. A wrong clock can then, in a rare case, end a
    /// recording of another program, so the owner has to allow it. A plan of an older version has it off.
    /// </summary>
    public bool GoesOnAfterRestart { get; init; }

    /// <summary>What is wrong with the plan, or null.</summary>
    public string? FindFault(int analogChannels) => this switch
    {
        { Channels.Count: 0 } => "Choose at least one input.",
        _ when Channels.Distinct().Count() != Channels.Count || Channels.Any(c => c < 0 || c >= analogChannels) =>
            $"The board has the inputs AI0 to AI{analogChannels - 1}.",
        { RateHz: < 1 or > 1000 } => "Choose a rate from 1 to 1000 samples per second.",
        { CollectEveryMinutes: < 5 or > 1440 } => "Choose 5 minutes to 24 hours between two collections.",
        { Label.Length: > 80 } => "Choose a name of 80 characters at most.",
        _ => null,
    };
}

/// <summary>A recording that the monitor started, by the name of its file.</summary>
public sealed record StartedFile(string Name, DateTimeOffset StartedAt, string? Label)
{
    /// <summary>How often its download broke off, with no other download that worked since.</summary>
    public int BrokenDownloads { get; init; }

    public DateTimeOffset? LastTriedAt { get; init; }

    /// <summary>The part with which the last download broke off. The others come first then.</summary>
    public string? BrokenPart { get; init; }

    /// <summary>The serial number of the board that has it, once the owner has chosen another one.</summary>
    public string? Serial { get; init; }

    public int RateHz { get; init; }

    /// <summary>The time of its first sample, by the count of the board. Null: the board did not tell it, and the start was a little before it.</summary>
    public DateTimeOffset? FirstSampleAt { get; init; }

    /// <summary>Whether it comes straight to this computer, and not to the card.</summary>
    public bool IsLive { get; init; }

    /// <summary>Set on the board before the start. A stream with another mark is not this recording. Null: a later stream has replaced it.</summary>
    public long? Mark { get; init; }

    /// <summary>The choice of its plan. A stop removes the plan before it looks at the stream.</summary>
    public bool GoesOnAfterRestart { get; init; }

    /// <summary>Where its stream goes: 0 is USB, 1 is WiFi, 2 is the SD card.</summary>
    public int Interface { get; init; }

    /// <summary>How many samples the board had taken when the monitor last knew its stream. Null: it has not yet.</summary>
    public long? SeenSamples { get; init; }

    /// <summary>When that was.</summary>
    public Moment? Seen { get; init; }

    /// <summary>Where its stream was on the counter of the board then. Null: the board did not tell it.</summary>
    public StreamClock? Clock { get; init; }

    /// <summary>The board streams, but nothing proves that it is this recording. The monitor does not touch it then.</summary>
    public bool IsInDoubt { get; init; }

    /// <summary>What the board counted at its end.</summary>
    public long? Counted { get; init; }

    /// <summary>What went wrong with it, for the owner.</summary>
    public IReadOnlyList<string> Faults { get; init; } = [];

    /// <summary>The sensors on its inputs, as they were at its start.</summary>
    public IReadOnlyList<Sensor> Sensors { get; init; } = [];
}

/// <summary>The recordings of a month that can be deleted, as the question to the owner names them.</summary>
/// <param name="Mark">Another one when any file of the month came, went or changed, also one that stays. Only what the owner saw in the question is deleted.</param>
/// <param name="From">The day of the first one, by the clock where it was recorded.</param>
/// <param name="Kept">How many of this month the monitor still needs.</param>
public sealed record MonthToDelete(string Month, string Mark, int Files, long Size, DateOnly? From, DateOnly? To, int Kept);

/// <summary>What an input measures now, before a recording.</summary>
/// <param name="Volts">Null: the board has no value for it.</param>
/// <param name="Value">What its sensor makes of the volts. Null without a sensor, and for a voltage that the sensor can't give.</param>
public sealed record InputReading(int Input, double? Volts, string? Name, string? Unit, double? Value);

/// <summary>A card that does not take the recording. It ends when the card took all data for a while.</summary>
public sealed record CardTrouble(DateTimeOffset Since, string Text)
{
    /// <summary>How often the card failed since then.</summary>
    public int Failures { get; init; }

    /// <summary>How often the monitor went around the card since then.</summary>
    public int Detours { get; init; }

    /// <summary>Until when the samples come straight to this computer. Null: the monitor uses the card.</summary>
    public DateTimeOffset? DetourUntil { get; init; }
}

public sealed record MonitorEvent(DateTimeOffset At, bool IsProblem, string Text);

/// <summary>What survives a restart of the monitor.</summary>
public sealed record SavedState
{
    public string? Host { get; init; }
    public int Port { get; init; } = BoardSession.DefaultPort;

    /// <summary>The serial number of the board. It finds the board again when its address changes.</summary>
    public string? Serial { get; init; }

    public RecordingPlan? Plan { get; init; }

    /// <summary>What is connected to the analog inputs, one at most for each.</summary>
    public IReadOnlyList<Sensor> Sensors { get; init; } = [];

    /// <summary>When the values of sensors are an alarm, one at most for each.</summary>
    public IReadOnlyList<ValueLimit> Limits { get; init; } = [];

    /// <summary>The file that the board writes now, as far as the monitor knows.</summary>
    public StartedFile? Current { get; init; }

    /// <summary>Files that the monitor started and does not have yet.</summary>
    public IReadOnlyList<StartedFile> ToCollect { get; init; } = [];

    public CardTrouble? CardTrouble { get; init; }

    /// <summary>Where on the card the last file was: 0 is the folder of the recordings, 1 is P001 in it, and so on.</summary>
    public int CardFolder { get; init; }

    public DateTimeOffset? LastCollectedAt { get; init; }

    public IReadOnlyList<MonitorEvent> Events { get; init; } = [];
}

/// <summary>Keeps the state in one file. A stop of the computer in the middle leaves the old file.</summary>
public sealed class StateStore(string path)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The state was there and could not be read. It is kept beside the new one.</summary>
    public bool WasUnreadable { get; private set; }

    /// <summary>A file of the same board, beside this one.</summary>
    internal string PathBeside(string name) => Path.Combine(Path.GetDirectoryName(path)!, name);

    public SavedState Load()
    {
        if (!File.Exists(path))
        {
            return new SavedState();
        }

        try
        {
            return JsonSerializer.Deserialize<SavedState>(File.ReadAllText(path), _json) ?? new SavedState();
        }
        catch (JsonException)
        {
            File.Move(path, path + ".unreadable", overwrite: true);
            WasUnreadable = true;
            return new SavedState();
        }
    }

    public void Save(SavedState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SafeFile.Replace(path, stream => JsonSerializer.Serialize(stream, state, _json));
    }
}
