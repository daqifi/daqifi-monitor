---
schemaVersion: 1
pattern: automation
swimlane: Recording checker → Library
status: draft
version: 1
---

# Check a recording for gaps

The owner must not trust a recording with gaps. So the monitor reads each one, and compares it with the counters of the board.

## Invariants

- INV-077 — Call a recording complete only if the clock of the board shows no gap in its files or between them, the board counted no loss and no write error, and at most the last second of its samples is missing. Else say what is missing, or that nobody knows.
- INV-089 — Give each file that arrived a mark, also while other files of its recording are still on the card. Then say so, and check again when they are here.
- INV-102 — After a stream that can be the one of another program, don't use the counters of the board for our file. Say that nobody knows if the end is missing. Such a stream can begin and end between two looks. So use the counters only if they have more samples than a stream could have that began after the last look.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| An hour at 10 Hz without a fault | The files are here | Call it complete. |
| Two writes failed, and 8 seconds are missing | The files are here | Say that 80 of 36,000 samples are missing. |
| Five samples are lost between two files | The files are here | Say that 5 samples are missing. It is less than a second, but it is not the end. |
| The board cut a sample in two: one file has its start, and the next one its rest | The files are here | Call it complete. The board lost nothing, but the table does not have this one sample. |
| The board had no power | Its file is here | Say that the end is missing. |
| One of three files can't be read | The other two are here | Say that some files are still on the card, so nobody knows if it is complete. |
| Another program ended the recording and streamed for a while | Our file is here | Give no number of missing samples. |
| Our recording ended, and another program streamed for a while, all between two looks | Our file is here | Say that the board stopped by itself. Give no number of missing samples, and don't blame the card, also after a write error in an earlier recording. |
| The connection broke off during a recording without the card | The file is finished | Say that data is missing after it. |

## Not known yet

The limit of one second is a choice. Compare the counter `TotalSamplesStreamed` with the files of a real board.
