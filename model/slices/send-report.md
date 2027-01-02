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
- INV-153 — Send the list of the recordings only until the server has all of them, and again when it changed on either side. The list of a year with a file each hour is 1 MB, and there are 1,440 reports a day.
- INV-201 — Send the list of alarms on values once, and then only the alarms that changed or are gone. Changes of a list that the server does not have change nothing there; it gets all of it. The server shows the list and can't change it. It names the time at which the monitor had this list last. A report that neither brings the list nor says that it is still the same does not make it newer.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The monitor knows the server | A minute is over | Send the state and the names of the recordings here. |
| The server has all recordings of the list | A minute is over | Send the state without the list. |
| The server lost a file or started again | It gets a report without the list | Send the list at once. |
| An alarm is open, and its value changes each second | A minute is over | Send this alarm, and not the 2,000 others. |
| The monitor started again, and its first report comes without the list | The owner makes a PDF report on the server | It has the time of the older list, and says that later alarms and confirmations can be missing. |
| The server is an older one that knows no list of alarms | A minute is over | Send no list. |
| The server is out of reach | The board is due for a collection | Collect as always. Report again at the next minute. |
| Someone without the key sends a report | The server gets it | Refuse it and change nothing. |

## Limits

The list of alarms has the names that people wrote when they confirmed one. They go to the owner's server too.

The original file of the board contains the serial number, and the server gets that file.
