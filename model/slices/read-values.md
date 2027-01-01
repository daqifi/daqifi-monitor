---
schemaVersion: 1
pattern: state-view
swimlane: Recording → Prometheus
status: draft
version: 1
---

# Read the values

Prometheus asks every few seconds, and takes each answer as the state of that moment.

## Invariants

- INV-129 — Never give an old value as a new one. Leave out what the board told before the contact was lost. Give the voltage of an input only while the samples come straight to this computer, and only if the last one is at most 10 seconds old.
- INV-130 — Answer from what the monitor already knows. A request never makes it ask the board.
- INV-131 — Give the voltage that the recording has for the same sample.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board records to its card | Prometheus asks | Give its state, the counters of the recording and the times of the collections. Give no voltages. |
| The samples come straight to this computer | Prometheus asks | Also give the last voltage of each input, and the digital inputs if they are recorded. |
| The board is out of reach | Prometheus asks | Say so, with the time of the last contact. Give no battery and no voltage, and don't say whether it records. |
| Another program streams from the board | Prometheus asks | Say that the recording of the monitor does not run. |
| A board has a name with a quote or a line break in it | Prometheus asks | The answer is still valid. |

## Which values come when

The board refuses to give a voltage while it records to its card. In the firmware source of 3.10.0, `MEASure:VOLTage:DC?` is not among the questions that it answers during a stream. So with the card, the voltages come with each collected file, at the earliest every 5 minutes. Prometheus takes no values from the past, so these can't go there.

The monitor looks at the board once a minute. So the state is up to one minute old while the board is in contact.
