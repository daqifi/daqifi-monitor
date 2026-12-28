---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Recording
status: draft
version: 1
---

# Start a recording

The board records to its own card. A recording needs neither the network nor this computer to go on.

## Invariants

- INV-012 — Refuse a recording without inputs, with an input that the board does not have, or with a rate outside 1 to 1,000 samples per second.
- INV-013 — Give each file a new name. Never write over a file on the card.
- INV-014 — Say that a recording started only after the board confirmed it.
- INV-015 — Keep no plan after the board refused a start. Do not try it again without the owner.
- INV-016 — Keep the plan on the disk, so that a restart of the computer does not lose the recording.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board is ready | The owner starts 3 inputs at 10 Hz | Record them to a file named by the time of the start. |
| The card has a file with that name | The board gets the start | Refuse. Leave the file as it is. |
| The card can't be written | The owner starts | Show the refusal. Record nothing and keep no plan. |
| A recording runs | The computer starts again | Go on with the same plan. Collect the file when it is due. |

## Board settings

A start sets the inputs, the digital port, the format, the destination and the largest file size of the board. Another program can find these changed.
The largest file size is 500 MB, because the board can't send a file of 1 GB or more. A longer recording goes on in a second file.
