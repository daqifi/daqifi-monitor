using System.Globalization;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor;

/// <summary>What <see cref="CardCopier"/> needs of the monitor.</summary>
internal interface ICopyHost
{
    SavedState Saved { get; }

    /// <summary>Whether the board is on a USB cable.</summary>
    bool IsUsb { get; }

    /// <summary>Changes the saved state, and keeps it on the disk.</summary>
    void Change(Func<SavedState, SavedState> change);

    /// <summary>Adds a line to the list of events.</summary>
    void Note(string text, bool isProblem = false);

    /// <summary>Writes only to the log. The list of events also goes out in messages, so a path on this computer belongs here.</summary>
    void Log(string text);

    /// <summary>Shows what the monitor does at this moment.</summary>
    void Show(string text, long done = 0, long total = 0);
}

/// <summary>
/// Copies files from the card of the board to this computer, and keeps which ones still have to come. It starts and stops no
/// recording: the board has to be idle, and the caller has to hold it.
/// </summary>
internal sealed class CardCopier(ICopyHost host, RecordingLibrary library, TimeProvider time)
{
    private const int MaxBrokenDownloads = 3;
    private const string CableHelps = "Over a USB cable, a board can give files that it refuses over WiFi.";

    internal static readonly TimeSpan LongestWait = TimeSpan.FromHours(8);

    /// <summary>
    /// Copies the recordings that the monitor does not have yet. One that the card can't give stays on the list, and the next one
    /// still comes. When the connection ends or this computer can't save a file, the rest waits for the next time.
    /// </summary>
    /// <param name="retryBroken">Whether to try also those that did not come through and have to wait.</param>
    internal async Task CopyWaitingAsync(Board board, BoardStatus status, bool retryBroken, CancellationToken ct)
    {
        foreach (var started in host.Saved.ToCollect.Where(f => IsHere(f) && (retryBroken || IsDue(f))).ToList())
        {
            // Counted before the try, so that it also holds when the connection ends or the computer stops.
            CountBroken(started.Name);
            try
            {
                await CopyRecordingAsync(board, started, status, ct);
            }
            catch (BoardRefusedException e)
            {
                // The card can't give this file. The connection is good, so the next one can still come.
                host.Note(host.IsUsb ? e.Message : $"{e.Message}. {CableHelps}", isProblem: true);
                continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The disk of this computer. The board must not wait for it without a recording.
                host.Log($"{started.Name} can't be saved here: {e.Message}");
                host.Note($"{started.Name} can't be saved here. Is the disk of the computer full? The file stays on the card, and the monitor tries again.", isProblem: true);
                break;
            }
            catch (BoardUnreachableException) when (!host.IsUsb && started.BrokenDownloads + 1 == MaxBrokenDownloads)
            {
                host.Note($"{started.Name} did not come in full after {MaxBrokenDownloads} tries. The monitor tries it again later. {CableHelps}", isProblem: true);
                throw;
            }

            // The others keep their wait. One that always ends the connection would otherwise stop the recording after each hour.
            host.Change(s => s with { ToCollect = s.ToCollect.Where(f => f.Name != started.Name).ToList() });
            library.ForgetHealth(started.Name);
        }
    }

    /// <summary>
    /// Copies a recording of the monitor by its name, without the list of the card. The board goes on in log_…-1.bin,
    /// log_…-2.bin and so on at the largest file size, and after each write error. It notes each file when it closes it.
    /// So after a loss of power, the last file is not in the note, and the monitor tries the next names. A file that
    /// can't be read does not keep the others there. One that ended the connection comes last at the next try.
    /// </summary>
    private async Task CopyRecordingAsync(Board board, StartedFile started, BoardStatus status, CancellationToken ct)
    {
        var noted = await board.GetPartsAsync(started.Name, ct) ?? [];
        var isWholeNote = noted.Count > 0 && started.Counted is not null;
        var stem = Path.GetFileNameWithoutExtension(started.Name);
        var missing = 0;
        var hasFolder = false;
        BoardRefusedException? refusal = null;
        Func<Task>? last = null;
        for (var part = 0; part < noted.Count || (!isWholeNote && missing < 2); part++)
        {
            var path = part < noted.Count ? noted[part].Path : null;
            var name = path is not null ? path[(path.LastIndexOf('/') + 1)..]
                : part == 0 ? started.Name : string.Create(CultureInfo.InvariantCulture, $"{stem}-{part}.bin");
            var first = part == 0 ? started : started with { StartedAt = default, FirstSampleAt = null };
            if (name == started.BrokenPart && library.FindCardName(name) is null)
            {
                missing = 0;
                last = async () =>
                {
                    if (!await CopyPartAsync(path, name, first, isNext: false))
                    {
                        host.Note($"{name} is not on the card.", isProblem: true);
                    }
                };
                continue;
            }

            bool isThere;
            try
            {
                if (library.FindCardName(name) is { } here)
                {
                    // It can have come from another folder than the last file: of another recording, or before a change of boards.
                    isThere = true;
                    host.Change(s => s with { CardFolder = FolderOf(here.CardPath) });
                }
                else
                {
                    isThere = await CopyPartAsync(path, name, first, isNext: part > 0 && hasFolder);
                }
            }
            catch (BoardRefusedException e)
            {
                refusal ??= e;
                missing += path is null ? 1 : 0;
                continue;
            }

            if (isThere)
            {
                missing = 0;
                hasFolder |= path is null;
                continue;
            }

            missing += path is null ? 1 : 0;
            if (part == 0 || path is not null)
            {
                host.Note($"{name} is not on the card.", isProblem: true);
            }
        }

        if (last is not null)
        {
            await last();
        }

        if (refusal is not null)
        {
            throw refusal;
        }

        if (hasFolder && library.List().All(r => r.Recording != started.Name))
        {
            host.Note($"{started.Name} is empty on the card.", isProblem: true);
        }

        async Task<bool> CopyPartAsync(string? path, string name, StartedFile first, bool isNext)
        {
            try
            {
                return path is null
                    ? await CopyFromAnyFolderAsync(board, name, first, status, isNext, ct)
                    : await TryCopyAsync(board, path, first, status, ct);
            }
            catch (BoardUnreachableException)
            {
                host.Change(s => s with { ToCollect = s.ToCollect.Select(f => f.Name == started.Name ? f with { BrokenPart = name } : f).ToList() });
                throw;
            }
        }
    }

    private async Task<bool> TryCopyAsync(Board board, string path, StartedFile started, BoardStatus status, CancellationToken ct)
    {
        try
        {
            await CopyAsync(board, path, null, started, status, ct);
            return true;
        }
        catch (BoardRefusedException e) when (e.IsMissingFile)
        {
            return false;
        }
    }

    /// <summary>A full folder makes the board use the next one: none, P001, P002 and so on. The search begins at the last one.</summary>
    private async Task<bool> CopyFromAnyFolderAsync(Board board, string name, StartedFile started, BoardStatus status, bool isNext, CancellationToken ct)
    {
        // The next file of a recording is in the same folder, or in the one after it.
        for (var i = 0; i <= (isNext ? 1 : Board.MaxFolder); i++)
        {
            var folder = (host.Saved.CardFolder + i) % (Board.MaxFolder + 1);
            var path = folder == 0 ? name : string.Create(CultureInfo.InvariantCulture, $"P{folder:000}/{name}");
            if (await TryCopyAsync(board, path, started, status, ct))
            {
                host.Change(s => s with { CardFolder = folder });
                return true;
            }
        }

        return false;
    }

    /// <summary>The number of the folder in a path on the card, as P003/log_1.bin.</summary>
    private static int FolderOf(string path) =>
        path.Split('/') is [.., ['P', _, _, _] folder, _] && int.TryParse(folder.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    /// <summary>After some broken downloads, the tries are 1, 2, 4 and then 8 hours apart.</summary>
    internal bool IsDue(StartedFile file) => IsHere(file) &&
        (file.BrokenDownloads < MaxBrokenDownloads
        || file.LastTriedAt is not { } last
        || last - time.GetUtcNow() > MonitorEngine.SmallCorrection // the clock went back
        || time.GetUtcNow() - last >= TimeSpan.FromHours(Math.Min(Math.Pow(2, file.BrokenDownloads - MaxBrokenDownloads), LongestWait.TotalHours)));

    /// <summary>Whether the board that is chosen now has this file on its card.</summary>
    internal bool IsHere(StartedFile file) => file.Serial is null || file.Serial == host.Saved.Serial;

    private void CountBroken(string name) => host.Change(s => s with
    {
        ToCollect = s.ToCollect.Select(f => f.Name == name ? f with { BrokenDownloads = f.BrokenDownloads + 1, LastTriedAt = time.GetUtcNow() } : f).ToList(),
    });

    /// <summary>Copies one file of the card. Without <paramref name="started"/>, it is one of another program.</summary>
    internal async Task CopyAsync(
        Board board, string cardPath, long? size, StartedFile? started, BoardStatus status, CancellationToken ct)
    {
        var name = cardPath[(cardPath.LastIndexOf('/') + 1)..];
        host.Show($"Downloading {name}");
        var info = await library.AddAsync(
            board,
            cardPath,
            size,
            started is null ? null : new RecordingOrigin(
                started.Name, started.RateHz, started.Label, started.StartedAt == default ? null : started.StartedAt, started.Counted, started.Faults)
            {
                FirstSampleAt = started.FirstSampleAt,
                Sensors = started.Sensors,
                Board = status.RecordedBy,
            },
            status.Configuration,
            time.GetUtcNow(),
            new ActivityProgress(host, $"Downloading {name}"),
            ct);
        if (info is not null)
        {
            host.Note($"{name} is here ({MonitorEngine.Bytes(info.Size)}).");
        }
    }

    /// <summary>Reports at once. <see cref="Progress{T}"/> reports later, from another thread, also after the end.</summary>
    private sealed class ActivityProgress(ICopyHost host, string text) : IProgress<(long Done, long Total)>
    {
        public void Report((long Done, long Total) value) => host.Show(text, value.Done, value.Total);
    }
}
