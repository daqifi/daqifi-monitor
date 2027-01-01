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
- INV-013 — Give each file a new name, also when the clock goes back. Never write over a file on the card or on this computer.
- INV-014 — Say that a recording started only after the board confirmed it.
- INV-015 — Keep no plan after the board refused the start on its card and straight to this computer. Do not try it again without the owner.
- INV-016 — Keep the plan on the disk, so that a restart of the computer or a loss of its power does not lose the recording. If it can't be read all the same, keep the damaged file and tell the owner.
- INV-086 — When the card refuses the start, open it anew and try two more times. Then send the samples straight to this computer, and say so.
- INV-104 — On a Mac and on Windows, keep the computer from going to sleep by itself while a recording should run or a file has still to come. The display may turn off.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board is ready | The owner starts 3 inputs at 10 Hz | Record them to a file named by the time of the start. |
| The card has a file with that name | The board gets the start | Refuse. Leave the file as it is. |
| The card refuses the first start | The second one works | Record to the card. |
| The card can't be written | The owner starts | Record straight to this computer, see [record without the card](record-without-card.md). |
| The board refuses that too | The owner starts | Show the first refusal. Record nothing and keep no plan. |
| A recording runs | The computer starts again | Go on with the same plan. Collect the file when it is due. |
| The saved plan is damaged | The monitor starts | Keep the damaged file. Say that the owner has to choose the board and start again. |

## Sleep

A computer that sleeps collects nothing, and loses the samples that come straight to it. On Windows, the monitor asks for this within a minute after the start, and gives it back when the last file is here. On a Mac, it asks for as long as it runs. On Linux, the owner turns the automatic suspend off. Nothing prevents the sleep of a laptop whose lid is closed.

## Board settings

A start sets the inputs, the digital port, the format, the destination and the largest file size of the board. Another program can find these changed.
The largest file size is 500 MB, because the board can't send a file of 1 GB or more. A longer recording goes on in a second file.
