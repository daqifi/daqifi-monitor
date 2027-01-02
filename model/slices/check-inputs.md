---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
covers: show-inputs
---

# Check the inputs

The owner has connected a sensor and wants to know if the wiring is right, before a recording that runs for days.

## Invariants

- INV-190 — Read the inputs only of a board that does not record and that no other program uses, and only after the owner has asked for it. Start no stream, and write nothing to the card.
- INV-191 — Put the board back as it was: the inputs that were off, and the standby. Change nothing when another program streams by then, or has chosen other inputs.
- INV-192 — End the check when something else needs the board, such as the start of a recording, when the page is closed or hidden, and after 5 minutes. Say why it ended, and show no old values.
- INV-193 — Show the volts of each input, and beside them the value of its sensor with its unit. Show "no value" when the board has none. Never show 0 V for it.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board is ready | The owner opens "Check the inputs" | Show all inputs, once a second. |
| The board is in standby | The owner opens and closes it | Switch the board on, show the inputs, and put the board back into standby. |
| `AI3` has the sensor "Oven 2" | The owner corrects a point of the sensor during the check | Show the new value with the next reading. |
| A check runs | The owner starts a recording | End the check, put the board back, and start the recording. |
| A check runs | The owner opens the check on another device | End the first one and say so there. |
| The board is on a cable, and a check runs | Another program starts a stream over WiFi | End the check. Leave the inputs and the power of the board alone. |
| A check runs | Another program switches `AI5` off | Show "no value" for `AI5`. |
| The board records | The owner opens the page | Offer no check. |

## What the board does

By the source of firmware 3.10.0, a board that does not stream measures its inputs all the time, and `MEASure:VOLTage:DC?` gives the last value of each. For an input that is off it gives 0, and after a start of the board all are off. In standby it measures none and gives 9.91E+37. During a stream it refuses the question. So the check has to switch on the board and its inputs.

With more inputs on, the board can lower the sampling rate that it remembers. It does not raise it again. That matters only for a program that starts a stream without a rate.

The monitor keeps the connection for the whole check. The board serves one connection of a kind, so no other program reaches it over the same one.

## Limits

- If the cable or the monitor fails during a check, the board stays on, and so do its inputs. The next start of a recording sets the inputs anew.
- During a recording to the card the board gives no voltages ([Look at the board](look-at-board.md)).
