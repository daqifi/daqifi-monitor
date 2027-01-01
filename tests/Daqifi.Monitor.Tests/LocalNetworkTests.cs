using System.Net.Sockets;
using Daqifi.Monitor.Boards;

namespace Daqifi.Monitor.Tests;

public sealed class LocalNetworkTests
{
    [Theory(DisplayName = "INV-180: Only a Mac names its setting for the local network, and only after \"No route to host\"")]
    [InlineData(SocketError.HostUnreachable, true, true)]
    [InlineData(SocketError.HostUnreachable, false, false)]
    [InlineData(SocketError.ConnectionRefused, true, false)]
    public void Only_a_Mac_names_its_setting(SocketError error, bool isOnMac, bool namesIt)
    {
        var text = BoardSession.NoAnswer("192.0.2.10", 9760, new SocketException((int)error), isOnMac);

        Assert.StartsWith("No board answers at 192.0.2.10:9760.", text, StringComparison.Ordinal);
        Assert.Equal(namesIt, text.Contains("System Settings, Privacy & Security, Local Network", StringComparison.Ordinal));
    }
}
