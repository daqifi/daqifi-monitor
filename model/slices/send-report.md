---
schemaVersion: 1
pattern: automation
swimlane: Report clock → Web
status: draft
version: 1
---

# Send a report

The monitor calls the server, never the other way around. So nothing in the home network has to be opened.

## Invariants

- INV-047 — Report once a minute, also while a large file is on its way to the server.
- INV-048 — Accept data only with the key of the monitor.
- INV-049 — A server that is out of reach never delays the recording or a collection.
- INV-050 — Send the state of the board without its serial number.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The monitor knows the server | A minute is over | Send the state and the names of the recordings here. |
| The server is out of reach | The board is due for a collection | Collect as always. Report again at the next minute. |
| Someone without the key sends a report | The server gets it | Refuse it and change nothing. |

## Limits

The original file of the board contains the serial number, and the server gets that file.
