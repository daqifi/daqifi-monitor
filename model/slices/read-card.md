---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
---

# Read the card

The owner asks which files are on the card, to get one that another program recorded.

## Invariants

- INV-038 — Report a list that was cut off. Never show it as the whole card.
- INV-039 — Refuse while the board records.
- INV-040 — Warn before the list is read that the WiFi of the board can stop. The owner decides.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The card has a recording of the app | The owner reads the list | Show its name and size. |
| The board ends the list early | The owner reads the list | Show the failure and no files. |
