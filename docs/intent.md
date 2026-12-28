# Get the data of a board that is far away

A person leaves a Nyquist 1 at a machine, in a greenhouse or in a lab, and wants its data without going back. Today, somebody has to stand near the board to stop a recording and copy the file.

The board records to its own SD card, so a break of the network costs nothing. A small program on a computer in the same network collects the files. The person opens its page from anywhere.

## Scope

Start with one board, one computer beside it and one owner. Record analog inputs and the digital port to the card over WiFi. Bring the files here, show them as charts and save them as tables.
Tailscale carries the page to the phone of the owner. Whoever does not want Tailscale can put the web version on a server of their own. It has one owner with a password, and it only shows.

Do not add live values, outputs, several boards, alarms on measured values or firmware updates yet.

## How we will check the result

- The owner starts, collects and stops a recording from a phone in another network.
- A recording runs for a week. Its files arrive without anyone near the board.
- Every gap in the data has a cause in the list of events, or is the pause of a collection.
- Each file here is the same as the file on the card, byte for byte.

## Later

A board that connects to a server by itself, so that no computer is needed beside it. That needs new firmware. The server side is a [draft](../model/slices/receive-board.md).

Track scope and release decisions in [GitHub Issues](https://github.com/daqifi/daqifi-monitor/issues). The [evidence](evidence.md) separates what was measured from what is assumed.
