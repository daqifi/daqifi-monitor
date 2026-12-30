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
- INV-035 — If the board is only out of reach, leave its recording alone. Collect it when the board is back.
- INV-092 — After a loss of power, a board on a USB cable is in standby. Switch it on, wait until it says that it is on and 5 seconds more. Only then switch its WiFi module off, copy the file and start the next one. Leave a board in standby alone while no recording needs it.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board stopped after 20 minutes | The next look comes | Keep the file of 20 minutes, start the next file and report the stop. |
| The board has no power for a minute, on a USB cable | The next look comes | Switch it on, copy the file that was cut and record on the card again. |
| The board has no network for five hours | It is back | Keep one file with all five hours. |

## From a real board

On 2026-12-30, a board without a battery had no power for one minute. Version 0.2.3 did not switch it on. The board refused to switch its WiFi module off, to send the file and to start. After three failures, the monitor recorded straight to the computer, which switched the board on. A little over 4 minutes were lost. In the firmware source (3.10.0), standby is the state after a start, unless the owner saved `SYSTem:POWer:AUTOOn 1`.

## Limit

Without a USB cable to the computer, nothing can switch a board on after a loss of power. It is not in the network in standby.
