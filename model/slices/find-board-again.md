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
- INV-091 — When a board on a USB cable is gone, look for it at once, and then at every fifth look.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board got another address, and a second board is in the network | Three looks failed | Find the board by its serial number and leave the other one alone. |
| The board moved to another USB socket | The next look comes | Find it by its serial number and record on. |
| The board is off | Three looks failed | Find nothing. Search again after 15 more. |

## Not known yet

On 2026-12-29, version 0.2.3 did not show a real board again after it moved to another USB socket. Someone chose the port by hand. That version searches after three failed looks. Nobody noted if it had that time.
