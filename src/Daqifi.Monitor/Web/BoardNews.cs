namespace Daqifi.Monitor.Web;

/// <summary>What other programs get of a board, besides its inputs. What is not known now is null.</summary>
/// <param name="Online">Whether the monitor reached the board at its last look.</param>
/// <param name="Wanted">Whether the owner has started a recording and not stopped it.</param>
/// <param name="Live">Whether the inputs are known now.</param>
/// <param name="Trouble">What the owner was told and is not over.</param>
public sealed record BoardNews(
    string Name, bool Online, DateTimeOffset? LastContact, bool Wanted, bool? Recording, bool Live, int? Battery, long? Samples,
    long? LostSamples, bool CardTrouble, long? CardFree, DateTimeOffset? LastCollection, DateTimeOffset? NextCollection, string? Trouble)
{
    /// <summary>The rules are those of <see cref="ValuesText"/>.</summary>
    public static BoardNews Of(Station station, MonitorView view)
    {
        var now = view.Online ? view.Board : null;
        var records = now is not null && view.Current is { IsInDoubt: false } && now.Recording;
        return new BoardNews(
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
}
