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
- INV-099 — Stop a stream only when all of this fits: the serial number of the board, the place where the stream goes, the mark that the monitor set before the start, the rate, samples that did not go back, and one of two proofs that no later stream can give. Either the starting stamp of the stream is that of the recording (INV-123), or it has more samples than a stream could have that began after the monitor last saw the recording. Measure that time with the running time of the computer, never only with its clock. The same rule holds for each stop, for a collection, after a card failure and for the greeting over USB. Otherwise leave the stream alone.
- INV-123 — A starting stamp proves a recording only together with the time since the last look, so closely that a stream which began one turn of the counter later does not fit. After a restart of the computer, take that time from its clock. Ask the owner when the clock does not fit, when the board does not tell the stamp, or when its answers leave a chance above 1 in 1,000 that another stream fits.
- INV-006 — Use only the questions that the board answers during a recording, so that a look never disturbs one.
- INV-007 — Continue to look after any failure. No failure of one look ends the monitor.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board records | A minute passes | Store its battery and that it records. |
| The app streams from the board | A minute passes, also when a collection is due | Store that the board is in use. Change nothing on it. |
| Another program ended the recording and started one of its own | A look, a collection or a stop comes | Leave it alone, say so on the page and in an alert. Record again after it ends. |
| The monitor or the network was off for ten hours, and the board recorded on | The next look comes | Know the recording by its mark and its samples, and go on. |
| The computer restarted, and the board recorded on | The next look comes | Know the recording by its starting stamp and the clock, and go on. |
| The computer restarted with a wrong clock, and the board recorded on | A look comes | Leave the stream alone and ask the owner. Go on at the next look after the clock is right. |
| Another program started a recording exactly one turn of the counter after ours | A look, a collection or a stop comes | Leave it alone and ask the owner. |
| The computer restarted, and another program replaced the recording meanwhile, with or without a stop | The next look comes | Leave the stream alone and ask the owner. |
| The computer restarted, and the board does not tell its time stamps | The next look comes | Leave the stream alone and ask the owner. The recording goes on. |
| The clock of the computer was set, forward or back | A look, a collection or a stop comes | Decide the same as with the right clock. |
| The monitor saw a recording for 5 seconds, and then nothing for 20 hours | The next look comes | Know the recording by its starting stamp, and go on. Without time stamps, ask the owner. |
| The monitor saw a recording for one minute, and then nothing for days | The next look comes | Leave the stream alone and ask the owner. |
| Another board has the address now, also between two connections of one start | A look, a start or a stop comes | Leave it alone and look for the own board. |
| The board has no network for five hours | The network is back | Store its state again at the next look. |

## How a stream proves whose it is

The board does not tell the name of its file during a stream (firmware source, 3.10.0). It does tell the largest file size that was set last and the rate, and its counters start at zero with each stream. So the monitor sets another largest size before each start, a little below 500 MB, and keeps it as the mark of that recording. At each look it also keeps how many samples the board had.

A program that sets no size leaves the mark there. So the mark alone proves nothing. The rate has to be the same too, because the samples of a faster stream could fit by chance. Another stream can only have begun after the monitor last saw its own. The board has to have more samples than such a stream could have by now, with 0.05% for the clocks. So each start keeps its connection for 5 seconds. No other program can start a stream then, and the recording is 5 seconds ahead of each later one.

The clock of a computer can be wrong or be set. So the monitor measures the time since its last look with the running time of the computer, which nobody can set and which goes on during sleep. That holds only until the computer restarts. From then on only the starting stamp together with the clock proves a recording. A restart ends a recording that comes over USB from a board without a battery, so there is nothing to decide then. On Windows it also ends when the user who runs the monitor logs out. The service of the installer has no login, so an update does not end it.

Without the starting stamp, a recording that the monitor saw only for a short time can't prove itself after a long break. After 5 seconds this lasts for less than 3 hours, after one minute for about 1.5 days. Then the owner has to decide, although the recording is the monitor's own. The recording itself goes on.

### The starting stamp

The board has a 32-bit counter that runs from its start at 42 MHz and begins again after about 102 seconds. No stream resets it. The timer that takes the samples has the same source. Each sample is therefore a fixed number of counts after the one before, and the board tells that number. `SYST:SYSInfoPB?` tells the count at the last sample, and `TimerISRCalls` in `SYST:STR:STATS?` how many samples the stream was due until then. The last count, less the counts of all those samples, is where the stream began. Each stream begins somewhere else, also one that another program starts without a stop. (Firmware source, 3.10.0.)

At each look the monitor asks for the number of samples, the count, and the number of samples again. It keeps these values. At the next look, the counts between both have to be those of a whole number of samples that is possible by the numbers of samples. They can be off by 0.02 ms, for the time that the board needs to read its counter. On a real board they were off by 0.0003 ms at most.

The board goes on between the questions, so several numbers of samples are possible. Each makes it more likely that another stream fits by chance: 1 in 2.5 million for one number at 42 MHz, and 1 in 1,000 for 2,555. With more than that the answers prove nothing. At 1,000 samples per second, that is 2.5 seconds for both looks together. Each look that fits leaves fewer possible numbers for the next one. This chance matters only for a stream that also has the mark, the rate and enough samples.

A stream that began exactly one turn of the counter later, or several, has the same starting stamp, and that is no matter of chance. But it lasts at least 102 seconds less. So the time that the board counted since the last look has to be the time that passed on the computer, within 10 seconds and 0.05%. That leaves out every other turn for about 22 hours after the last look. Later, the starting stamp proves nothing any more, and only the samples can.

After a restart of the computer, that time comes from its clock. A clock alone proves nothing, because it can be wrong. Here a wrong clock makes the monitor ask, and it can only mislead it if it is wrong by just the time that is missing and the other stream also began at the right place on the counter. A computer without a battery for its clock asks until the network has told it the time.

The starting stamp does not prove a recording that has ended, because nobody knows when it did. So the reason for an early end still needs the samples.

The event register of the board (`STATus:OPERation:EVENt?`) would be simpler, but any program on the same kind of connection clears it by reading it. By the source, a start over a running stream also leaves no event there. A real board refused such a start while it recorded to its card, so this concerns streams that go to a computer, also after the card failed.

The monitor can't ask for the count over the connection that carries the stream. So a recording straight to the computer has no starting stamp. An early build of 3.10.0 that refuses its state during a recording has none either. Both keep the proof by samples.

A recording that began with version 0.2.11 or older has no mark. Stop it before the update, or with "Stop it anyway".

## Limits

The board refuses to give voltages during a recording to its card. The page shows no live values.
A board can stop answering over WiFi until someone turns it off and on. The monitor can't do that from a distance.
