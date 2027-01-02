# For your network administrator

What DAQiFi Monitor opens, what it connects to, and who can reach what. The ports are the usual ones. You can choose others.

## Nothing is open at first

After the installation, only the computer of the monitor can open its page. The monitor connects to your boards, and to nothing on the internet: it sends no statistics and looks for no updates.

| From | To | For | When |
| --- | --- | --- | --- |
| The monitor | UDP 30303, broadcast in the local network | The search for boards | When you look for boards, and when a board doesn't answer at its address |
| The monitor | TCP 9760 on the board | Commands and recordings | Always, with a board on WiFi |
| The same computer | TCP 8787 | The page | Always |

With a board on a USB cable, you need no network at all. The Windows installer adds one rule to the firewall, for the answers of the boards to the search. It is for the local network only.

## What you can turn on

| From | To | For | Protection |
| --- | --- | --- | --- |
| Prometheus | TCP 8789 on the monitor | State and live values | A token. No encryption |
| A control system | TCP 4840 on the monitor | OPC UA | A name and a password. Always encrypted |
| The monitor | Your MQTT broker, TCP 1883 or 8883 | State and live values | What your broker asks for. Encrypted with `mqtts://` |
| The monitor | Your InfluxDB, for example TCP 8086 | Samples of finished recordings | A token. Encrypted with `https://` |
| The monitor | The address for messages, for example at Slack, TCP 443 | Messages when something is wrong | Always encrypted, except to the same computer |
| The monitor | Your server with the web version, TCP 443 | The page for anywhere | A key. Always encrypted, except to the same computer |
| Your HTTPS proxy | TCP 8788 on that server | The web version behind the proxy | No encryption of its own. Let only the proxy reach it |

The web version answers only its own server at first, on TCP 8788. Started with `--web --name`, it listens on that port on all IPv4 addresses of the server. Put a proxy with HTTPS in front of it, and close the port to everybody but that proxy.

Prometheus and OPC UA are for the same computer at first. Choose "Other computers can reach it" to open the port for others, and open it in the firewall too. Both can only read: no command and no recording is behind these ports. The [guide for other programs](other-programs.md) has the steps.

## Who can do what

- **Everybody who uses the computer of the monitor** can open the page, start and stop recordings, and change the settings. The page has no password.
- **Everybody in your Tailscale network** can do that too, after you ran `tailscale serve`, except for the address for messages and the ports for other programs. Those change only on the computer itself. [Limit the access](https://tailscale.com/kb/1018/acls) if other people are in that network.
- **Everybody in the network of a board** can send commands to it, also without the monitor. The board has no password of its own. In a network with people you don't trust, put the boards into a separate WiFi that only the computer of the monitor can reach, or use the USB cable.
- **The owner of the web version** sees the state and the recordings with a password. Nobody can control a board there.
- **Everybody with a link that the owner shared** sees one recording of the web version and can download it as CSV, without a password. That ends when the link expires or the owner ends it. They don't get the original file and can't control a board.

A board that isn't in your WiFi opens one of its own, and that one has no password at first.

## Where secrets are

The settings are in the [data folder](getting-started.md#where-things-are). The address for messages, the token for InfluxDB, the password for MQTT and the key of the web version are in files that only the monitor and the administrators can read. Of the password for the web version, the token for Prometheus and the password for OPC UA, the monitor keeps only a hash.

If you find a security problem, [tell us in private](../SECURITY.md).
