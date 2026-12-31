---
schemaVersion: 1
pattern: automation
swimlane: Recording guard → Recording
status: draft
version: 1
covers: watch-recording
---

# Resume a recording

A board that had no power, or a card with an error, ends a recording. The owner is far away, so the monitor starts it again.

## Invariants

- INV-033 — If the board does not record although it should, collect its file and start the next one.
- INV-034 — Report that the board had stopped by itself.
- INV-035 — If the board is only out of reach, leave its recording alone. Collect it when the board is back, and say if it still streams this recording. That is no proof that the card took the samples, so say that only the check of the file shows it.
- INV-092 — After a loss of power, a board on a USB cable is in standby. Switch it on, wait until it says that it is on and 5 seconds more. Only then switch its WiFi module off, copy the file and start the next one. Leave a board in standby alone while no recording needs it.
- INV-093 — Copy the file that a loss of power ended, and mark it with gaps. The board adds a file to its note when it closes the file, so this one is not in the note. If the file is empty or gone, say so. If the board refuses it, say so and keep it on the list.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board stopped after 20 minutes | The next look comes | Keep the file of 20 minutes, start the next file and report the stop. |
| The board has no power for a minute, on a USB cable | The next look comes | Switch it on, copy the file that was cut and record on the card again. |
| The board has no network for five hours | It is back | Keep one file with all five hours. |

## From a real board

On 2026-12-30, a board without a battery had no power for one minute. Version 0.2.3 did not switch it on. The board refused to switch its WiFi module off, to send the file and to start. After three failures, the monitor recorded straight to the computer, which switched the board on. A little over 4 minutes were lost. In the firmware source (3.10.0), standby is the state after a start, unless the owner saved `SYSTem:POWer:AUTOOn 1`.

In version 0.2.3.1 the board recorded on the card again 13 and 17 seconds after two power cuts. The cut files stayed on the card without a message: the note beside each one was there and empty, and the monitor took that for a recording without files.

## Limit

Without a USB cable to the computer, nothing can switch a board on after a loss of power. It is not in the network in standby.
