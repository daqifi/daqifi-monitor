---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
---

# Connect a board

The owner chooses the board that the monitor looks after. The monitor and the board are in the same network.

## Invariants

- INV-001 — Accept an address only after a DAQiFi board answered there.
- INV-002 — Skip what an earlier program left unread on the connection. Never take it for an answer.
- INV-003 — Keep the serial number of the board on this computer, so that the board can be found again. Leave it out of exported files.
- INV-004 — Refuse another board while a recording runs.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| No board is chosen | The owner gives the address of a board | Show the board, its battery and the free space of its card. |
| Nothing answers at the address | The owner connects | Say that no board answers there. Keep the board that was chosen before. |
| A recording runs | The owner gives another address | Refuse. Say that the recording must be stopped first. |

## One client at a time

The board serves one connection at a time and closes the next one. So the monitor connects for a short time, asks and leaves.
The page can also search the network for boards. The search shows an address and connects to nothing.
