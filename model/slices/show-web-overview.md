---
schemaVersion: 1
pattern: state-view
swimlane: Web → Owner
status: draft
version: 1
---

# Show the overview on the web

The owner sees the page of the monitor, with the same charts and files. It only shows, it does not control the board.

## Invariants

- INV-057 — Show when the last report came. After 5 minutes without one, say that the monitor is silent. Never show an old state as the state of now.
- INV-178 — For a silent monitor, say what becomes of the recording: one on the SD card goes on without the computer, and one straight to the computer does not.
- INV-058 — Offer no control of the board, and refuse each request for one.
- INV-116 — Keep the recordings and links of each board apart. Show and watch the boards of the last report, and no others. An older monitor or server goes on with the first board.
- INV-118 — Pass over a list of boards that is older than the one that is here, whatever report brings it. A removed board, its recordings and its links come back only when the owner adds the board again.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The last report is a minute old | The owner opens the page | Show the state, the charts and the files. |
| The last report is an hour old | The owner opens the page | Say that the monitor is silent and since when. The recordings stay available. |
| A board records straight to the computer, without its SD card | The monitor has been silent for 5 minutes | Say that the board records nothing if the computer is off. |
| No report came yet | The owner opens the page | Say how to connect the monitor. |
| The monitor looks after two boards | The owner opens the page | Show both in a list. |
| The owner removed a board from the monitor | The next report comes | Take the board from the list, send no alert about it and let its links open nothing. Its files stay on the server. When the board is added again, all of it is back. |

## Open questions

- Should the owner also start and stop a recording from here? Then a stolen password can stop a recording. I recommend no for the first version. Tailscale still offers it.
