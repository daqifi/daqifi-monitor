---
schemaVersion: 1
pattern: state-view
swimlane: Recording → Control system
status: draft
version: 1
---

# Read the boards over OPC UA

A control system subscribes to values and keeps them for years under their addresses. So an address must keep its meaning, and a value must say when it is not known.

## Invariants

- INV-147 — Give no old value as a new one, and a voltage only under the rules for other programs ([INV-129](read-values.md), [INV-131](read-values.md)). A value that is not known has a bad status and no number.
- INV-148 — Only give values. A program can't write one, and can't start, stop or remove anything. A question never makes the monitor ask the board ([INV-130](read-values.md)).
- INV-149 — The address of a value has the number of the board and not its name. A new name changes only what people see. A board that the owner adds or removes is there or gone without a new connection.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board records to its card | A program reads | Give the state. The inputs have the status "out of service". |
| The samples come straight to this computer | A second passes | Each input that is recorded has its newest voltage. |
| The board is out of reach | A program reads | `Online` is false. The battery, the recording and the inputs have the status "no communication". |
| The owner gives the board a new name | A program reads the address from before | It gets the values of the same board. |
| The owner removes a board | A program is subscribed to it | Its values are gone. Those of the other boards go on. |
| A program writes to an address | The request arrives | Refuse it. |

## Limits

One value a second is the newest sample, and not a mean. InfluxDB gets all samples.

The server has no history and no alarms. A historian keeps what it reads.
