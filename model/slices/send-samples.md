---
schemaVersion: 1
pattern: automation
swimlane: Library → InfluxDB
status: draft
version: 1
covers: find-unsent-files, unsent-files-after-a-sending
---

# Send the samples to InfluxDB

The samples of a recording go to the database after their file is here and checked. So a break of the network, or a recording to the card, costs no sample there.

## Invariants

- INV-134 — Send every sample of each file at least once. A second sending of the same file changes nothing in the database, so give each sample the same time and the same names again.
- INV-135 — Give each sample its time by the clock of the board, counted from the first sample. Take the time of the first sample from the count of the board a few seconds after the start, or from the arrival of a live sample, and not from the moment of the command. The table of the recording has the same times.
- INV-136 — Place a later file of a recording by the stamps of the board, so that samples lost between two files leave a gap. If the file before it is not here, don't send it.
- INV-137 — No failure of the database holds up a recording or the board. Go on after it with the same file, also after a restart. A file that the database refuses for its content does not hold up the others, and the page names it.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A file came from the card, and it is checked | A minute passes | Send its samples with their times, although they are an hour old. |
| The database is off for a day | It is back | Send all files that came meanwhile. |
| The connection breaks in the middle of a file | The next minute comes | Send the whole file again. The database has each sample once. |
| The database is busy, or takes only so much in five minutes | It answers 429 or 503 | Wait for as long as it says, and go on in the same file. |
| Another program has a file open | Its turn comes | Go on with the next one, and try this one again each minute. |
| The server finds a request too large | It answers 413 | Send smaller requests. If even one sample is too large, leave out the rest of the file, say so on the page and go on with the next one. |
| The monitor restarts | A minute passes | Send only what the database does not have yet. |
| A recording has three files, and the card failed between the first and the second | They are here | The second one begins as much later as the board counted. |
| The database keeps data for a week, and a file is older | The file is sent | Name the file and the reason on the page. Go on with the next one. |

## Limits

The clock of the board is off by up to 0.005%, about 4 seconds in a day. Each file that the monitor starts begins at the right time again.

Over WiFi at 1,000 samples a second, a board with firmware 3.10.0 fell 4.4 ms behind in 18 seconds. Over USB at the same rate it did not. The firmware can miss a sample while it is busy with WiFi. It counts no loss then, and gives the later samples a time that is too early ([firmware issue 1723](https://github.com/daqifi/daqifi-nyquist-firmware/issues/1723)). That this is the cause here is not proven yet.

If the monitor itself stopped during a live recording, or the connection broke right after a start, only the moment of the command is known. Then all samples of the file are a few seconds early.

The stamps of the board begin again after about 102 seconds. If more than that is missing between two files of one recording, the later file is too early by a multiple of it.

A recording straight to this computer goes to the database when its file ends, not sample by sample. A file that another program recorded has no exact start, so its name tells it, to the second. The monitor can't send a file without a date in its name. The page names it.

If the owner changes the name of a board between two sendings of one file, the samples are there under both names.
