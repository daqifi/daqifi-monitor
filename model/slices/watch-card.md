---
schemaVersion: 1
pattern: translation
swimlane: Counters of the board → Board
status: draft
version: 1
covers: find-failed-card
---

# Watch the SD card

When its card fails, a board goes on sampling. From outside it looks healthy. So the monitor compares the counters of the board at each look.

## Invariants

- INV-068 — At each look during a recording, read what the board streamed, what its card got, what was lost and how many writes failed. Ask only questions that the board answers then.
- INV-069 — The card has failed if the board switched it off, if it lost data at three looks in a row, or if it got nothing for three looks while the board streamed at least 4,096 bytes. A slow recording that writes seldom is no failure. After a recording that ended between two looks, blame the card only with the proof of INV-102, because another program can have used it. Without the proof, start the next file. After three such ends in a row with the card off, record without the card, and don't claim to know the reason.
- INV-070 — Take a USB stream for our own recording without its card only if the same stream has written to the card and has the proof of INV-099. Leave any other stream alone.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board switched its card off and streams to USB, where nobody listens | The next look comes | The card has failed. |
| The board stopped a while after that | The next look comes | The card has failed. This is no loss of power. |
| Nothing reaches the card, and the board does not count a loss | Some minutes pass | The card has failed. |
| One input at 1 sample per second | The card gets nothing between two looks | Wait. |
| Another program streams over USB with the card off | A look comes | Leave the board alone. |

## From the firmware source, 3.10.0

After a write error, the board waits 3 seconds for its card. If the card is not back, the board switches it off and sends the stream to USB. `SYST:STR:STATS?` gives the counters, also during a recording. `SdBytesWritten` also counts writes that failed, so a rise of it alone proves nothing.
