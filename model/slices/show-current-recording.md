---
schemaVersion: 1
pattern: state-view
swimlane: Recording → Owner
status: draft
version: 1
---

# Show the current recording

Answer one question: does the recording run, and when do I get its data?

## Invariants

- INV-017 — Show the time of the next collection, or that the owner has to ask for it.
- INV-018 — Before a start, say how long the recording will pause at each collection.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A recording is collected every hour | The owner opens the page | Show its inputs, its rate, the start of the file and the next collection. |
| 16 inputs at 1,000 Hz are chosen, collected every hour | The owner looks at the form | Say how much a day needs, and that each collection pauses the recording for minutes. |

## Estimate

A row has about 10 bytes, and each input up to 2 more. The board sends about 290 KB per second over WiFi, as the bench tests of the firmware measured.
