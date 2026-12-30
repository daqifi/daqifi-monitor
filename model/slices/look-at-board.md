---
schemaVersion: 1
pattern: translation
swimlane: Board state → Board
status: draft
version: 1
---

# Look at the board

Once a minute, the monitor asks the board how it is.

## Invariants

- INV-005 — Send only questions while another program streams from the board. Never stop that stream.
- INV-099 — Stop a stream only when all of this fits: the serial number of the board, the place where the stream goes, the mark that the monitor set before the start, and the number of samples since the monitor last saw the recording. The same rule holds for each stop, for a collection, after a card failure and for the greeting over USB. Otherwise leave the stream alone.
- INV-006 — Use only the questions that the board answers during a recording, so that a look never disturbs one.
- INV-007 — Continue to look after any failure. No failure of one look ends the monitor.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board records | A minute passes | Store its battery and that it records. |
| The app streams from the board | A minute passes, also when a collection is due | Store that the board is in use. Change nothing on it. |
| Another program ended the recording and started one of its own | A look, a collection or a stop comes | Leave it alone, say so on the page and in an alert. Record again after it ends. |
| The computer was off for ten hours, and the board recorded on | The next look comes | Know the recording by its mark and its samples, and go on. |
| Another board has the address now | A look comes | Leave it alone and look for the own board. |
| The board has no network for five hours | The network is back | Store its state again at the next look. |

## How a stream proves whose it is

The board does not tell the name of its file during a stream (firmware source, 3.10.0). It does tell the largest file size that was set last, and its counters start at zero with each stream. So the monitor sets another largest size before each start, a little below 500 MB, and keeps it as the mark of that recording. At each look it also keeps how many samples the board had.

A program that sets no size leaves the mark there, but its samples begin later. The monitor sees a difference of more than 3 seconds plus 0.2% of the time since it last saw the recording. One case stays open: another program ends the recording and starts at the same rate, does not set the size, and does both within these few seconds after the monitor last saw the recording.

A recording that began with version 0.2.11 or older has no mark. Stop it before the update, or with "Stop it anyway".

## Limits

The board refuses to give voltages during a recording to its card. The page shows no live values.
A board can stop answering over WiFi until someone turns it off and on. The monitor can't do that from a distance.
