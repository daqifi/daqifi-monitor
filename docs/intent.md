# Get the data of a board that is far away

A person leaves a Nyquist 1 at a machine, in a greenhouse or in a lab, and wants its data without going back. Today, somebody has to stand near the board to stop a recording and copy the file.

The board records to its own SD card, so a break of the network costs nothing. A small program on a computer in the same network collects the files. The person opens its page from anywhere.

## Scope

One computer looks after one board or several, for one owner. Record analog inputs and the digital port to the card over WiFi. Bring the files here, show them as charts, and save them as tables or as a report.
Tailscale carries the page to the phone of the owner. Whoever does not want Tailscale can put the web version on a server of their own. It has one owner with a password, and it only shows.

The owner can let other programs read the state of the boards and the values: a dashboard in Grafana, a database, a home automation or the control system of a factory. That is off at first, and no program can change anything through it.

The owner can set limits for a sensor, and gets a message when its value leaves them. That is no safety device.

Do not add outputs or firmware updates yet. Do not draw live values on the page of the monitor: that is the work of a dashboard.

## How we will check the result

- The owner starts, collects and stops a recording from a phone in another network.
- A recording runs for a week. Its files arrive without anyone near the board.
- Every gap in the data has a cause in the list of events, or is the pause of a collection.
- Each file here is the same as the file on the card, byte for byte.

## Later

A board that connects to a server by itself, so that no computer is needed beside it. That needs new firmware.

Track scope and release decisions in [GitHub Issues](https://github.com/daqifi/daqifi-monitor/issues). The [evidence](evidence.md) separates what was measured from what is assumed.
