---
schemaVersion: 1
pattern: automation
swimlane: Board search → Board
status: draft
version: 1
covers: watch-connection
---

# Find the board again

A router can give the board another address after a restart, and another USB socket gives it another port. The monitor looks for it by its serial number.

## Invariants

- INV-036 — Use a new address only for the board with the same serial number. Never record on another board.
- INV-037 — Go on with the recording at the new address.
- INV-091 — When the USB port of the board is gone, look for the board at once, and then at every fifth look. While the port is there and only the board is silent, wait for three failed looks, as in a network. A search opens each USB port, also one that another program needs.
- INV-117 — With `--no-search`, open no port and ask no address but those that the owner gave. A board at a new address is then not found again.
- INV-179 — Search the USB ports and the network each for itself. When the computer refuses one search, use what the other one finds. A search that fails never ends the looks at a board.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board got another address, and a second board is in the network | Three looks failed | Find the board by its serial number and leave the other one alone. |
| The board moved to another USB socket | The next look comes | Find it by its serial number and record on. |
| The computer does not let the monitor into the local network, and the board moved to another USB socket | The next look comes | Find the board on its cable and record on. |
| The board on a USB cable does not answer, and its port is there | The next look comes | Try the same port again, and open no other one. |
| The board is off | Three looks failed | Find nothing. Search again after 15 more. |

## Not known yet

No real board has been found again at another port or address yet. On 2026-12-30, version 0.2.4 searched on a computer with two boards and opened the port of the other one. On 2026-12-29 a board moved to another USB socket, and someone chose its port by hand after 26 seconds. Version 0.2.3 searches only after three failed looks, so it had no time to find the board.
