---
schemaVersion: 1
pattern: state-view
swimlane: Web → Visitor
status: draft
version: 1
---

# Show a shared recording

Answer one question for somebody who sees DAQiFi for the first time: what did this board measure?

## Invariants

- INV-083 — Show the name, the start, the pictures and whether the recording is complete. Give all samples as a table. Leave out the serial number of the board, its address and the original file, which has the serial number in it.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A link works | A visitor opens it on a phone | Show the pictures of all inputs, in volts. |
| The recording has gaps | A visitor opens it | Say what is missing. |
| The link has ended | A visitor opens it | Say so, and show nothing of the recording. |
