---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
covers: remove-limit, show-limits
---

# Set when a value is an alarm

The owner says which values of a sensor are good. All others are an alarm.

## Invariants

- INV-164 — No sensor has a limit until the owner sets one. Only a sensor with a limit gives an alarm or a message. Where the limit is set, say to which server the message goes and what is in it: the name of the sensor, its value and the limit.
- INV-168 — Refuse a limit that has no answer: no number, a lowest value that is not below the highest one, or an input without a sensor. Refuse another unit for a sensor that has a limit, because the numbers would mean something else. A change that the disk does not take changes nothing, and the owner hears that.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| "Oven 2" has no limit | It gets 300 °C hot | Give no alarm and send nothing. |
| "Oven 2" has the limit 200 °C | The owner sets 220 °C | End the open alarm, because it was about the old limit, and compare with the new one at once. |
| "Oven 2" has a limit in °C | The owner changes its unit to °F | Refuse, and say that the alarm has to be turned off first. |
| "Oven 2" has a limit | The owner removes the sensor | Remove the limit too. |

## Decisions

A limit counts at once, and a sensor counts from the next file ([INV-157](set-up-sensor.md)). The alarm always uses the newest setup of the sensor. So an owner who corrects a sensor during a long file has the right alarm immediately.

Every device that may stop a recording may also change a limit: a stop ends the alarms as well. Each change is in the list of events. The address for messages stays under [INV-121](set-up-alerts.md).
