---
schemaVersion: 1
pattern: automation
swimlane: Card substitute → Recording
status: draft
version: 1
---

# Record without the card

When the card fails again and again, the samples come straight to the computer, over the same cable or network that the monitor uses. The owner can also choose this from the start.

## Invariants

- INV-073 — After three failures over a USB cable without 30 good minutes in between, let the board send its samples straight to this computer.
- INV-088 — Over WiFi, do that after the first loss of data or failure of the card during a recording. Copy its files with the next collection, because the board records nothing during a copy.
- INV-074 — Give the card its next try after 1 hour, then after 2, 4 and 8 hours. If it takes all data for 30 minutes, its trouble is over.
- INV-075 — Keep every sample that arrived, also when the monitor or its computer stops. The file has the same form as one from the card.
- INV-076 — If the connection breaks off, finish the file, say what happened and start the next one at once.
- INV-155 — While the board is away after that, try again after 2, 4, 8, 16 and 30 seconds, and then once a minute. Wait for the usual look if the recording broke off within its first minute, so that a board that fails at each start does not get one start after the other.
- INV-078 — Over a USB cable, switch the WiFi module of the board off before each recording, and on again after the stop. Wait 2 seconds before the start.
- INV-085 — Over a USB cable, keep the module off while the monitor copies files from the card or reads its list.
- INV-087 — Over a USB cable, start no recording on the card while the module is on. If the board refuses to switch it off, try again. After three failed starts, record straight to this computer.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The card fails 20 seconds after each start | Three minutes pass | Record straight to the computer for an hour, then try the card. |
| The board is on WiFi, and one write fails | The next look comes | Record straight to the computer. Copy the files of the card an hour later. |
| The card is good after that hour | It took all data for 30 minutes | Report that its trouble is over. |
| The clock of the computer goes back by days during that hour | The next look comes | Try the card then. |
| The card got its next try | The clock of the computer goes back | Stay on the card as long as it takes the data. |
| The connection breaks for a moment | The computer reports it | Start the next file within seconds. |
| The cable is pulled out for a minute | The board is back | Keep the first file with a note about the gap, and start another. Say in the list of events that the recording goes on, and in which file. |
| The connection over WiFi broke, or the monitor was killed, and the board sends its samples to the next connection | The next look comes | Stop that stream only with the proof that it is this recording. Then start another file, and say in the list of events that the recording goes on. |
| The board sends samples to this connection, and they come between the pieces of an answer | The monitor asks whose stream it is | Take the samples out first, and read the answer whole. |
| A recording comes straight to the computer | An error message or damaged bytes come between two samples | Keep the file with a note about the gap, say what came, and start another at once. |
| The board had no power | The next recording starts over USB | Switch the WiFi module off again. |

## Why the WiFi module goes off

It shares a bus with the card. In a small test on two boards, 4 of 4 recordings were clean with the module off, and 4 of 4 had 12 to 15 errors with it on (2026-12-29, firmware 3.10.0). The setting `LAN:ENAbled 0` is not enough, because the module keeps its power. `LAN:POWer 0` takes it away.

More runs gave 8 of 8 clean recordings with the module off, and errors or no start in 29 of 29 with it on. The errors came when the board was set to join a network, also when it got no connection. As its own access point, 4 of 4 were clean. With version 0.2.3 on a real board over WiFi only, 5 of 5 recordings to the card lost data. One straight to the computer, 2 minutes at 10 Hz, was complete. Without a wait after the module went off, 1 of 3 recordings did not start. Copies and lists failed at times with the module on.

## Limits

- Without a cable, the module has to stay on. Then the card can fail often, and the way around it needs a WiFi that works all the time.
- Without the card, nothing is recorded while the monitor or the connection is down.
- A connection can die without a word, for example when the router loses its power. The monitor notices that after 30 seconds without a sample, because a board can pause over WiFi for several seconds and go on.
- A break costs at least the time of a start, which is some seconds.
- Each try of the card and each new file makes a gap of some seconds or minutes.

## Open question

Over WiFi, should a recording start without the card from the beginning, until the firmware is corrected? The first version tries the card, because a board that is its own access point recorded without a fault. A card that fails costs the samples until the next look, and again at each try.
