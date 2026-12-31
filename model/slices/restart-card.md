---
schemaVersion: 1
pattern: automation
swimlane: Card guard → Recording
status: draft
version: 1
---

# Start again after a card failure

Over a USB cable, a write error can pass. The monitor keeps what the card has, opens the card anew and records on.

## Invariants

- INV-071 — When the card has failed over a USB cable, stop, copy what is on the card, switch the card off and on, and start the next file.
- INV-072 — No refusal of the card ends the attempts. Never delete, write over or format anything to get it back.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board switched its card off after 10 minutes | The next look comes | Over USB, copy the 10 minutes and record into a new file. |
| The board finds no card | Three starts failed | Stop using the card for a while, see [record without the card](record-without-card.md). |
