---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Library
status: draft
version: 1
---

# Copy a file from the card

The owner copies a file that another program recorded.

## Invariants

- INV-042 — Copy a file by the same rules as a collection, and compare its size with the list.
- INV-043 — Refuse while the board records.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The list shows a recording of the app | The owner copies it | Show it with the recordings. |
| A recording runs | The owner asks for a copy | Refuse. Say that the board can't send while it records. |
