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
- INV-022 — Try a broken download again. After three, record on and try it again after 1, 2, 4 and then every 8 hours, or when the owner asks. A copy of another file changes nothing about that wait. Only a file that the board does not find leaves the list.
- INV-023 — If the card can't give one file, continue with the next file, also of the same recording, and report it. If a file ended the connection, copy the others of its recording first at the next try.
- INV-024 — Find a file by its name, in each folder that the board uses. Never ask for the list of the card without the owner. Begin the search for the next file of a recording in the folder of the one before it.
- INV-025 — Collect every file that belongs to a recording, by the note that the board writes beside the first one. Without a note, try the next names. The board begins a new file at the largest size and after each write error.
- INV-101 — Keep the waiting files of a board when the owner chooses another one. Ask only the board that has them.
- INV-150 — If the disk of the computer has no room for the file, or takes no file at all, let the recording go on on the card. Collect when the disk takes files again. If a file can't be saved all the same, start the next recording at once.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| An hour is over | The clock is due | Copy the file. Start the next one with the same settings. |
| The clock of the computer goes back by days, as after a power cut on a Raspberry Pi without internet | The next look comes | Copy the file and start the next one, whose hour counts by the new clock. Ignore a correction of up to a minute. |
| The connection ends in the middle of the file | The next look comes | Copy the file again from its start. Then start the next file. |
| Three downloads broke off | The next look comes | Start the next file. Try the old one again at a later collection. |
| One file ends the connection each time, and the files of the next hours come | A day passes | Lose a look of recording at each try of this file, and try it less and less often. |
| No recording runs, and the card refused a file three times | An hour passes | Try the file again. |
| The folder on the card has 64 files | The board puts the next file into `P001` | Find it there. |
| Two writes failed during the recording | The collection comes | Copy all three files, whatever their size. |
| Two of three files are here, and the third is in the next folder | The owner chose another board and then this one again | Find the third file. |
| Files of the first board wait | The owner chooses another board | Say that they wait. Copy them when the owner chooses the first board again. |
| One of three files ends the connection each time | The next look comes | Copy the other two first. After three tries over WiFi, say that a USB cable can help. |
| The disk of the computer is full | An hour is over | Let the board record on, and say so once. Copy the file when there is room. |
| The disk of the computer became read-only | An hour is over | Let the board record on, and say so once. Copy the file when the disk takes it. |
| The recordings are in a folder on another computer | An hour is over | Copy the file there. Know the free space of that folder, as on a disk of this computer. |
| The recording is not on the card | The collection looks for it | Report that once and record on. |

## Why the monitor does not ask for the list

Over WiFi, a board with firmware 3.9.1 cut a long list after about 640 characters. It then stopped answering until someone turned it off and on ([daqifi-app #857](https://github.com/daqifi/daqifi-app/issues/857)). Nobody is near a board that is far away.

## Why the monitor does not give up on a file

On 2026-12-29 a real board refused files over WiFi. Hours later it sent two of them over its USB cable. Nobody knows yet if the cable, the WiFi module or the time made the difference. Six files that had waited made one hourly pause 45 seconds long, in place of 11 to 13.

## Open questions

- The card fills up, because nothing is deleted. Should the monitor delete a file after it checked the copy against the checksum of the board?
- The samples of the pause are missing. Recording on during a copy needs a change of the firmware.
