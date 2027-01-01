---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Recording
status: draft
version: 1
---

# Stop the recording

The owner ends the recording and gets the last file.

## Invariants

- INV-031 — Collect the last file right after the stop.
- INV-032 — Keep a stop that could not reach the board. Stop the recording at the next contact, and never start it again. Say that the recording stopped only when the board has stopped.
- INV-098 — Some firmware refuses to tell its state during a recording. Then ask only whether the board streams, and to where. When it refuses to tell to where, the stream can be that of another program. Then leave it alone, keep the stop open and tell the owner.
- INV-100 — When a stop is open and the board streams without the proof of INV-099, show that and offer the owner to stop it anyway, after a question. Only the owner decides this. Never do it on another board, or without an open recording of the monitor.
- INV-090 — Answer a stop as soon as the board has stopped, and copy the files after it. During a copy the board has stopped already, so answer at once.
- INV-154 — Stop the board also when this computer can't save a file, and when its disk got full before the stop. A board whose samples nobody can save does not stream on. Say then that the recording can start again if the monitor restarts before it can save, and finish the files when the disk takes them. A start that can't be saved does not begin. A setup that can't be saved does not count, and the owner hears it.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A recording runs | The owner stops it | Stop the board and say so. Then copy the last file and start no other. |
| The board has no network | The owner stops the recording | Say that the stop did not reach the board, and that it can still record. Stop it and copy the file when it is back. |
| The board refuses to tell its state | A minute passes, or the owner stops the recording | Show that it records, without its battery. Stop it at once, like any other board. |
| The board streams, and it can be another program | The owner stops the recording | Do not stop it. Say why, and offer "Stop it anyway". |
| A collection runs | The owner stops the recording | Say at once that it stopped. Finish the copy and start no next file. |
| The disk of the computer takes no file | The owner stops the recording | Stop the board. Say that the stop is not saved, and save it as soon as the disk takes it. |
| The disk got full some seconds ago during a recording straight to the computer | The owner stops the recording | Ask the board if it still streams, stop it, and only then say so. Finish the file when there is room, with a note that samples are missing. |
| The same, and the board can't be reached | The owner stops the recording | Say that the stop did not reach the board. Try again at each look, also while the disk is full. |

## Why the answer does not wait

On a real board over WiFi only, two of six stops with version 0.2.3 got no answer within 100 seconds. The board had stopped, but the monitor still tried to copy files that the card could not read (2026-12-29).

## Firmware that refuses its state

An early build of firmware 3.10.0 answered `SYSTem:SYSInfoPB?` with -221 during a recording to its card. Version 0.2.6 then called the board offline after a minute. A stop failed with it, and the board recorded on until somebody stopped it over USB (real board over WiFi, 2026-12-30).
