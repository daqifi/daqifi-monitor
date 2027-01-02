---
schemaVersion: 1
pattern: automation
swimlane: Monitor → Owner
status: draft
version: 1
---

# Send an alert without a web version

The monitor can send its alerts itself, to a webhook. That needs no server.

## Invariants

- INV-079 — Report a failed card at the look that finds it, once, and once when its trouble is over. Report a board that is out of reach or does not record after 15 minutes. Keep an address only if a test message reached it.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The card failed | The look finds it | Send what happened and where the samples go. |
| The card is still in trouble | The board goes out of reach for 15 minutes | Send that too. |
| The clock of the computer goes back by days | The board is out of reach | Count the 15 minutes from the next look, by the new clock. |
| The monitor starts again | The trouble is the same | Send nothing. |

## Limits

If the computer has no power or no internet, no message can come from it. Only the [web version](send-alert.md) sees that.
