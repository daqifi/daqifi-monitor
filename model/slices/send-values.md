---
schemaVersion: 1
pattern: automation
swimlane: Recording → MQTT broker
status: draft
version: 1
covers: find-news, news-after-a-message
---

# Send the values to MQTT

The broker has the newest state of each board at any time. Home Assistant shows each board by itself, without a line of configuration.

## Invariants

- INV-140 — The broker never shows a state that the monitor does not stand behind. When the monitor ends, loses its connection or can't send a state, the broker says that it is offline. It says online again only after it has the new state of every board. A value that is not known now is missing, or not available in Home Assistant.
- INV-141 — Send a voltage only under the rules for other programs ([INV-129](read-values.md), [INV-131](read-values.md)).
- INV-142 — Home Assistant has each board and each input once, also after a restart of the monitor, a new name or a change of the inputs. A board that the owner removes is gone there too. Never send the serial number of a board.
- INV-143 — No failure of the broker holds up a recording or the board. The monitor connects again by itself, also after broken settings are replaced.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board records to its card | The state changes, or a minute passes | Send the state. Send no voltages. |
| The samples come straight to this computer | 10 seconds pass | Also send the last sample of each input. |
| The board is out of reach | The monitor notices it | Say so. Its battery and its recording are not known. |
| The computer of the monitor loses its power | The broker notices it | The broker tells everyone that the monitor is offline. |
| A recording is in trouble for so long that the owner gets a message | The monitor sends its alert | The state has the same text, until the trouble is over. |
| The broker restarts without its memory | The monitor connects again | Send everything again. |
| The broker begins to refuse the messages | The monitor sends the state | Say on the page which topics to allow, and try again. |
| The next recording has other inputs | The first sample arrives | Home Assistant has the new inputs, and not the old ones. |

## Limits

One value every 10 seconds is the newest sample, and not a mean. InfluxDB gets all samples.
