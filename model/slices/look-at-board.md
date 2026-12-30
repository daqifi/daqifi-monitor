---
schemaVersion: 1
pattern: translation
swimlane: Board state → Board
status: draft
version: 1
---

# Look at the board

Once a minute, the monitor asks the board how it is.

## Invariants

- INV-005 — Send only questions while another program streams from the board. Never stop that stream.
- INV-006 — Use only the questions that the board answers during a recording, so that a look never disturbs one.
- INV-007 — Continue to look after any failure. No failure of one look ends the monitor.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board records | A minute passes | Store its battery and that it records. |
| The app streams from the board | A minute passes, also when a collection is due | Store that the board is in use. Change nothing on it. |
| The board has no network for five hours | The network is back | Store its state again at the next look. |

## Limits

The board refuses to give voltages during a recording to its card. The page shows no live values.
A board can stop answering over WiFi until someone turns it off and on. The monitor can't do that from a distance.
