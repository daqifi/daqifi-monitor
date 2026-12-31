---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
---

# Remove a board

A board goes to another place or is broken. The monitor no longer looks after it.

## Invariants

- INV-113 — Refuse while a recording should run or a file is on its way.
- INV-114 — Delete no recording, neither here nor on the card. Say where the recordings of this board are on this computer.
- INV-115 — When the owner adds the same board again, show its recordings again.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| Two boards are here, and one does nothing | The owner removes it | Show the other one. Keep the folder of the removed one. |
| The board records | The owner removes it | Refuse. Say that the recording must be stopped first. |
| There is only one board | The owner opens its page | Offer no way to remove it. The owner can choose another board in its place. |
| A file is still on the card | The owner removes the board | Remove it. The file stays on the card, and comes when the board is added again. |
