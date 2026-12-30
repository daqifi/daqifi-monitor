---
schemaVersion: 1
pattern: automation
swimlane: Board search → Board
status: draft
version: 1
covers: watch-connection
---

# Find the board again

A router can give the board another address after a restart. The monitor looks for it by its serial number.

## Invariants

- INV-036 — Use a new address only for the board with the same serial number. Never record on another board.
- INV-037 — Go on with the recording at the new address.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board got another address, and a second board is in the network | Three looks failed | Find the board by its serial number and leave the other one alone. |
| The board is off | Three looks failed | Find nothing. Search again after 15 more. |
