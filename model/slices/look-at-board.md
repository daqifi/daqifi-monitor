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
- INV-099 — Stop a stream only when all of this fits: the serial number of the board, the place where the stream goes, the mark that the monitor set before the start, the rate, and more samples than a stream could have that began after the monitor last saw the recording. Measure that time with the running time of the computer, never only with its clock. After a restart of the computer the proof is not possible. The same rule holds for each stop, for a collection, after a card failure and for the greeting over USB. Otherwise leave the stream alone.
- INV-006 — Use only the questions that the board answers during a recording, so that a look never disturbs one.
- INV-007 — Continue to look after any failure. No failure of one look ends the monitor.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board records | A minute passes | Store its battery and that it records. |
| The app streams from the board | A minute passes, also when a collection is due | Store that the board is in use. Change nothing on it. |
| Another program ended the recording and started one of its own | A look, a collection or a stop comes | Leave it alone, say so on the page and in an alert. Record again after it ends. |
| The monitor or the network was off for ten hours, and the board recorded on | The next look comes | Know the recording by its mark and its samples, and go on. |
| The computer restarted, and the board recorded on | The next look comes | Leave the stream alone and ask the owner. The recording goes on. |
| The clock of the computer was set, forward or back | A look, a collection or a stop comes | Decide the same as with the right clock. |
| The monitor saw a recording for one minute, and then nothing for days | The next look comes | Leave the stream alone and ask the owner. |
| Another board has the address now, also between two connections of one start | A look, a start or a stop comes | Leave it alone and look for the own board. |
| The board has no network for five hours | The network is back | Store its state again at the next look. |

## How a stream proves whose it is

The board does not tell the name of its file during a stream (firmware source, 3.10.0). It does tell the largest file size that was set last and the rate, and its counters start at zero with each stream. So the monitor sets another largest size before each start, a little below 500 MB, and keeps it as the mark of that recording. At each look it also keeps how many samples the board had.

A program that sets no size leaves the mark there. So the mark alone proves nothing. The rate has to be the same too, because the samples of a faster stream could fit by chance. Another stream can only have begun after the monitor last saw its own. The board has to have more samples than such a stream could have by now, with 0.05% for the clocks. So each start keeps its connection for 5 seconds. No other program can start a stream then, and the recording is 5 seconds ahead of each later one.

The clock of a computer can be wrong or be set. So the monitor measures the time since its last look with the running time of the computer, which nobody can set and which goes on during sleep. That holds only until the computer restarts. After a restart, the monitor can't tell its recording from one that another program began meanwhile, and the owner decides. A restart ends a recording that comes over USB from a board without a battery, so there is nothing to decide then. On Windows it also ends when the user who runs the monitor logs out. The service of the installer has no login, so an update does not end it.

The price: a recording that the monitor saw only for a short time can't prove itself after a long break. After 5 seconds this lasts for less than 3 hours, after one minute for about 1.5 days. Then the owner has to decide, although the recording is the monitor's own. The recording itself goes on.

A recording that began with version 0.2.11 or older has no mark. Stop it before the update, or with "Stop it anyway".

## Limits

The board refuses to give voltages during a recording to its card. The page shows no live values.
A board can stop answering over WiFi until someone turns it off and on. The monitor can't do that from a distance.
