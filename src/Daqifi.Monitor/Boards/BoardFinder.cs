using Daqifi.Core.Device.Discovery;

namespace Daqifi.Monitor.Boards;

public sealed record FoundBoard(string Name, string Serial, string Host, int Port);

public interface IBoardFinder
{
    /// <summary>Asks the network which boards are there. It takes some seconds.</summary>
    Task<IReadOnlyList<FoundBoard>> FindAsync(CancellationToken ct);
}

public sealed class NetworkBoardFinder : IBoardFinder
{
    public async Task<IReadOnlyList<FoundBoard>> FindAsync(CancellationToken ct)
    {
        using var finder = new WifiDeviceFinder();
        var devices = await finder.DiscoverAsync(TimeSpan.FromSeconds(4), ct);
        return devices
            .Where(d => d.IpAddress is not null)
            .Select(d => new FoundBoard(
                string.IsNullOrWhiteSpace(d.FriendlyName) ? d.Name : d.FriendlyName,
                d.SerialNumber,
                d.IpAddress!.ToString(),
                d.Port ?? BoardSession.DefaultPort))
            .ToList();
    }
}
