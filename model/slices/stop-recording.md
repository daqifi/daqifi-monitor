---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Recording
status: draft
version: 1
---

# Stop the recording

The owner ends the recording and gets the last file.

## Invariants

- INV-031 — Collect the last file with the stop.
- INV-032 — Keep a stop that could not reach the board. Stop the recording at the next contact, and never start it again.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A recording runs | The owner stops it | Stop the board, copy the last file and start no other. |
| The board has no network | The owner stops the recording | Say that the board can't be reached. Stop it and copy the file when it is back. |
| A collection runs | The owner stops the recording | Finish the copy and start no next file. |
