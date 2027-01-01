using System.Net.Sockets;
using Daqifi.Monitor.Boards;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Monitor.Tests;

public sealed class BoardFinderTests
{
    private static readonly FoundBoard _onCable = new("USB cable", "1", "/dev/ttyTEST", 0);
    private static readonly FoundBoard _inNetwork = new("Greenhouse", "2", "192.168.1.40", 9760);

    [Fact(DisplayName = "INV-179: When the computer refuses the search in the network, a board on a cable is found, and the other way round")]
    public async Task One_refused_search_leaves_the_boards_of_the_other()
    {
        Assert.Equal([_onCable, _inNetwork], await FindAsync(Finds(_onCable), Finds(_inNetwork)));
        Assert.Equal([_onCable], await FindAsync(Finds(_onCable), Fails(new SocketException((int)SocketError.AccessDenied))));
        Assert.Equal([_inNetwork], await FindAsync(Fails(new UnauthorizedAccessException()), Finds(_inNetwork)));
        Assert.Equal([_inNetwork], await FindAsync(Fails(new TaskCanceledException()), Finds(_inNetwork)));
    }

    [Fact(DisplayName = "INV-179: A search ends when the monitor ends")]
    public async Task A_search_ends_when_the_monitor_ends()
    {
        using var end = new CancellationTokenSource();
        var finder = new BoardFinder(NullLogger.Instance)
        {
            Usb = Finds(_onCable),
            Network = async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return [];
            },
        };
        var search = finder.FindAsync(end.Token);

        await end.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
    }

    private static Task<IReadOnlyList<FoundBoard>> FindAsync(
        Func<CancellationToken, Task<IEnumerable<FoundBoard>>> usb, Func<CancellationToken, Task<IEnumerable<FoundBoard>>> network) =>
        new BoardFinder(NullLogger.Instance) { Usb = usb, Network = network }.FindAsync(default);

    private static Func<CancellationToken, Task<IEnumerable<FoundBoard>>> Finds(FoundBoard board) => _ => Task.FromResult<IEnumerable<FoundBoard>>([board]);

    private static Func<CancellationToken, Task<IEnumerable<FoundBoard>>> Fails(Exception e) => _ => Task.FromException<IEnumerable<FoundBoard>>(e);
}
