---
schemaVersion: 1
pattern: state-view
swimlane: Library → Owner
status: draft
version: 1
---

# Show the recordings

Answer one question: what did the board measure? The owner sees each file as a chart and takes it along as a table or as it was on the card.

## Invariants

- INV-026 — Show volts, with the calibration of the board that made the file.
- INV-027 — Give each value the time of its sample. Without a known start, show the time since the start and no date. In a table, write the offset from UTC that the recording began with, in whichever time zone the computer is that makes the table.
- INV-028 — Name each column by its input. A sensor has a column and a chart of its own name ([set up a sensor](set-up-sensor.md)).
- INV-029 — Show the lowest and the highest value of each part of the chart, so that a short peak stays visible.
- INV-030 — Serve only files of the recording folder, whatever name is asked for.
- INV-177 — Give the original file as it came, byte for byte, wherever the folder of the recordings is.
- INV-180 — Open the chart of a recording also when the disk of this computer takes no more files.
- INV-181 — Show the year with a date that is not in this year. After a year, `Jan 1` is two days.
- INV-152 — Send the page the list only when it changed, and read only the changed files for it. A year with a file each hour is 8,760 files.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| `AI0` and `AI5` were recorded for an hour at 10 Hz | The owner saves the table | Write 36,000 rows with a time, `AI0 (V)`, `AI5 (V)` and the digital column. |
| A recording has one short peak | The owner opens its chart | Show the peak. |
| The page has the list, and the owner deletes one of the files by hand | The page asks again | Send the new list without that file. |
| A recording from Denver is on a server whose clock is at UTC | The owner saves the table there | Write the times of Denver, each with `-07:00`, or `-06:00` in summer. |
| A file has no date in its name | The owner saves the table | Write the time since the start. |

## Limits

The clock of the computer dates a file when the monitor starts it. The board has no clock with a date.
