---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
---

# Connect a board

The owner chooses the board that the monitor looks after. The board is on a USB cable of the computer, or in the same network.

## Invariants

- INV-001 — Accept an address only after a DAQiFi board answered there.
- INV-002 — Skip what an earlier program left unread on the connection. Never take it for an answer.
- INV-003 — Keep the serial number of the board on this computer, so that the board can be found again. If the address is saved without it, take the number of the board that answers there. Leave it out of exported files.
- INV-004 — Refuse another board while a recording runs.
- INV-103 — If the settings can't be written, close the connection to the board all the same. Write them again at the next look.
- INV-182 — When a Mac says "No route to host", also name its setting for the local network. Say what to check, and no cause: the error is the same when nobody has the address.
- INV-198 — Take the number of inputs, their ranges and the resolution from the board itself, for up to 32 analog and 32 digital inputs. Show, record and pass on each of them with its own voltage. Keep no list of boards.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| No board is chosen | The owner gives the address of a board | Show the board, its battery and the free space of its card. |
| Nothing answers at the address | The owner connects | Say that no board answers there. Keep the board that was chosen before. |
| The Mac blocks the local network for the monitor | The owner connects, or a look comes | Say that no board answers there, and where the setting is. |
| A board with 32 analog inputs from -10 to 10 V | The owner records all of them | Each input has its own voltage on the page, in the file, in the report and in other programs. |
| A recording runs | The owner gives another address | Refuse. Say that the recording must be stopped first. |

## One client at a time

The board serves one connection at a time and closes the next one. So the monitor connects for a short time, asks and leaves.
The page can also search the network and the USB ports for boards. The search shows an address and changes nothing.

The address of a board on a cable is the name of its port, for example `/dev/cu.usbmodem1101` or `COM3`. The board sends a stream over USB in between its answers. If one comes when the owner connects, another program started it, and the monitor refuses the board.
