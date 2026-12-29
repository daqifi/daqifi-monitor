---
schemaVersion: 1
pattern: automation
swimlane: Recording sender → Web
status: draft
version: 1
covers: find-missing-recordings
---

# Send a recording

The server says which recordings it does not have. The monitor sends them one after the other, the newest first. It offers a recording after its check for gaps, so that the result goes with it.

## Invariants

- INV-051 — The server has a recording only if its size and its checksum are those of the monitor. Keep no part of a file.
- INV-052 — Send again what is missing on the server, also after a restart of either side.
- INV-053 — Write only into the folder of the recordings, whatever name is sent.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A collection brought a new file | The next report is over | Send the file. |
| The connection ends in the middle | The next report comes | Send the file again from its start. |
| The server lost its files | The next report comes | Send all of them again. |

## Limits

A broken transfer starts from the beginning. With a slow connection, keep the files small by collecting more often.

## Open questions

- How long should the server keep a recording? Nothing is deleted there yet, so its disk can fill up.
