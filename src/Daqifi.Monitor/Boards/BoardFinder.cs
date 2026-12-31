using Daqifi.Core.Device.Discovery;

namespace Daqifi.Monitor.Boards;

public sealed record FoundBoard(string Name, string Serial, string Host, int Port);

public interface IBoardFinder
{
    /// <summary>Looks for boards in the network and at the USB ports. It takes some seconds.</summary>
    Task<IReadOnlyList<FoundBoard>> FindAsync(CancellationToken ct);
}

public sealed class BoardFinder : IBoardFinder
{
    public async Task<IReadOnlyList<FoundBoard>> FindAsync(CancellationToken ct)
    {
        var usb = FindUsbAsync(ct);
        var network = await FindNetworkAsync(ct);

        // The cable first: it is the better way to the same board.
        return [.. await usb, .. network];
    }

    private static async Task<IEnumerable<FoundBoard>> FindUsbAsync(CancellationToken ct)
    {
        using var finder = new SerialDeviceFinder();
        var devices = await finder.DiscoverAsync(TimeSpan.FromSeconds(8), ct);
        return devices
            .Where(d => d.PortName is not null && BoardSession.IsUsb(d.PortName))
            .Select(d => new FoundBoard("USB cable", d.SerialNumber, d.PortName!, 0));
    }

    private static async Task<IEnumerable<FoundBoard>> FindNetworkAsync(CancellationToken ct)
    {
        using var finder = new WifiDeviceFinder();
        var devices = await finder.DiscoverAsync(TimeSpan.FromSeconds(4), ct);
        return devices
            .Where(d => d.IpAddress is not null)
            .Select(d => new FoundBoard(
                string.IsNullOrWhiteSpace(d.FriendlyName) ? d.Name : d.FriendlyName,
                d.SerialNumber,
                d.IpAddress!.ToString(),
                d.Port ?? BoardSession.DefaultPort));
    }
}

/// <summary>Opens no port, for a computer on which other programs need theirs.</summary>
public sealed class NoFinder : IBoardFinder
{
    public Task<IReadOnlyList<FoundBoard>> FindAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FoundBoard>>([]);
}
