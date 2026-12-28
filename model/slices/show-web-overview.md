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
- INV-058 — Offer no control of the board, and refuse each request for one.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The last report is a minute old | The owner opens the page | Show the state, the charts and the files. |
| The last report is an hour old | The owner opens the page | Say that the monitor is silent and since when. The recordings stay available. |
| No report came yet | The owner opens the page | Say how to connect the monitor. |

## Open questions

- Should the owner also start and stop a recording from here? Then a stolen password can stop a recording. I recommend no for the first version. Tailscale still offers it.
