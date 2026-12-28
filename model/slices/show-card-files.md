---
schemaVersion: 1
pattern: state-view
swimlane: Board → Owner
status: draft
version: 1
---

# Show the files on the card

Answer one question: which files are on the card, but not here?

## Invariants

- INV-041 — Leave out the files that are in the recordings, and the checksum files of the board.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The card has two files, and one is here | The owner looks at the list | Show the other one. |
