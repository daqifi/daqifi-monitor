---
schemaVersion: 1
pattern: automation
swimlane: Recording guard → Recording
status: draft
version: 1
covers: watch-recording
---

# Resume a recording

A board that had no power, or a card with an error, ends a recording. The owner is far away, so the monitor starts it again.

## Invariants

- INV-033 — If the board does not record although it should, collect its file and start the next one.
- INV-034 — Report that the board had stopped by itself.
- INV-035 — If the board is only out of reach, leave its recording alone. Collect it when the board is back.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board stopped after 20 minutes | The next look comes | Keep the file of 20 minutes, start the next file and report the stop. |
| The board has no network for five hours | It is back | Keep one file with all five hours. |
