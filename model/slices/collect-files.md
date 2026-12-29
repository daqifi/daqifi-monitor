---
schemaVersion: 1
pattern: automation
swimlane: Collection clock → Library
status: draft
version: 1
---

# Collect the files

The board can't send a file while it records. A collection stops the recording, copies the file and starts the next one. The owner can also ask for a collection.

## Invariants

- INV-019 — Collect at the chosen interval, and start the next file after it.
- INV-020 — Count a file as collected only if the board said that it sent all of it and as many bytes arrived. Keep no part of a file.
- INV-021 — Never delete or change a file on the card.
- INV-022 — Try a broken download again. After three, record on and wait for a better connection or for the owner.
- INV-023 — If the card can't give one file, continue with the next file, also of the same recording, and report it.
- INV-024 — Find a file by its name, in each folder that the board uses. Never ask for the list of the card without the owner.
- INV-025 — Collect every file that belongs to a recording, by the note that the board writes beside the first one. Without a note, try the next names. The board begins a new file at the largest size and after each write error.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| An hour is over | The clock is due | Copy the file. Start the next one with the same settings. |
| The connection ends in the middle of the file | The next look comes | Copy the file again from its start. Then start the next file. |
| Three downloads broke off | The next look comes | Start the next file. Try the old one again at a later collection. |
| The folder on the card has 64 files | The board puts the next file into `P001` | Find it there. |
| Two writes failed during the recording | The collection comes | Copy all three files, whatever their size. |
| The recording is not on the card | The collection looks for it | Report that once and record on. |

## Why the monitor does not ask for the list

Over WiFi, a board with firmware 3.9.1 cut a long list after about 640 characters. It then stopped answering until someone turned it off and on ([daqifi-app #857](https://github.com/daqifi/daqifi-app/issues/857)). Nobody is near a board that is far away.

## Open questions

- The card fills up, because nothing is deleted. Should the monitor delete a file after it checked the copy against the checksum of the board?
- The samples of the pause are missing. Recording on during a copy needs a change of the firmware.
