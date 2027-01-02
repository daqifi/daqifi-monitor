---
schemaVersion: 1
pattern: automation
swimlane: Monitor → Owner
status: draft
version: 1
covers: show-values-outside, tell-about-value
---

# Watch the values

The monitor compares each sensor with its limits, and sends a message when one leaves them.

## Invariants

- INV-161 — Compare the mean of each second. An alarm begins when the value was outside for the time that the owner chose, and ends when it was inside for a minute. After a gap of more than 10 seconds, both times begin again.
- INV-162 — A sensor without a value is an alarm too, and does not end another one. Seconds without a value count neither as outside nor as inside: both times begin again. A broken wire must not look like a good value.
- INV-163 — Send a message when an alarm begins, every 15 minutes while it lasts and nobody has confirmed it, and once when it is over. An alarm that is over before its first message gets one message. If a message can't be sent, try again until it can. A restart of the monitor changes none of that. After a stop of the recording, send none again. The stop ends an open alarm with the time of the last sample.
- INV-166 — During a recording to the SD card, read each file once for alarms when it is here. An alarm can go on from one file to the next. If a file can't be read now, try again at each look, and let the later ones wait. After an hour, go on without it, and tell the owner.
- INV-167 — An alarm never disturbs a recording, also if the list of alarms can't be written.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The limit is 200 °C, for 30 seconds | A door opens, and the value is outside for 20 seconds | Nothing. |
| The same | The value stays outside | After 30 seconds, send "Oven 2 is 212.4 °C, above the limit of 200 °C since 14:05." |
| Nobody confirms it | 15 minutes pass | Send that the value is still outside. |
| The value swings around the limit | It is inside for 40 seconds and outside again | It is the same alarm, without another message. |
| The board records to its card, and the files come each hour | The value was outside for 10 minutes | After the copy, send one message with both times and the highest value. |
| The samples stop because the connection broke | An alarm is open | It stays open, and its next message has the time of the last value. |
| The clock of the computer goes back by days, as after a power cut on a Raspberry Pi without internet | The value is outside | Begin the alarm as always. Compare also if the limit was set by the old clock, and read no old file again. |
| The same | An alarm is open | End it with its last second, and say in the list and in a message that the clock went back. If the value is still outside, begin another alarm by the new clock. |
| The clock was days ahead | It comes back | Send the messages that are due, also about an alarm that ended in the wrong days. |
| The clock was days behind when a long live file began | It is set right, and the owner sets a limit | Compare the next samples of the same file with it. |

## Limits

- Firmware 3.10.0 gives no voltage while it records to the card, so such an alarm comes up to one collection later ([firmware issue 1821](https://github.com/daqifi/daqifi-nyquist-firmware/issues/1821)).
- Nothing compares the values while no recording runs, or an input that is not in the recording. The page says the second one at the sensor.
- A computer without power or internet sends nothing. The web version shows the alarms of the last report, and sends no message about them.
- This is not a safety device. It must not be the only thing that protects a person or a machine.
