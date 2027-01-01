---
schemaVersion: 1
pattern: state-view
swimlane: Library → Owner
status: draft
version: 1
covers: show-recording-report
---

# Report a recording

Answer one question: what can the owner hand to somebody who asks for proof? The owner gets one PDF about a recording. It can be printed, signed and kept beside the original files.

## Invariants

- INV-171 — The report has the lowest, the highest and the mean value of each input over all its files, with the times, and a chart that keeps the peaks. The name, the unit, the setup and the day of the calibration are those that the files were recorded with. If a setup changed between two files, each setup has its own line and chart.
- INV-172 — The owner chooses one file, all files with the same name, or a time. The report has the samples of that choice and no others, and says which time was asked for. If no sample could be read, say why and make no report.
- INV-173 — Say how long there are no samples, and where. Keep samples that were lost apart from the time between two files. Call a recording complete only if each of its files was checked and nothing is missing.
- INV-174 — Give the SHA-256 checksum of each original file. Compare each file with the checksum from its arrival, and name the files that have changed or can't be read, also one that only may belong to the chosen time. Making a report changes no file.
- INV-175 — Name the board that made the files: model, serial number and firmware. If a file does not say it, say that. Do not claim that a process, a sensor or the computer meets a standard or a regulation.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A batch ran for 8 hours, in 5 files | The owner makes a report of all recordings with its name | One report, with one chart for each input over the 8 hours. |
| The chosen time begins in the middle of a file | The owner makes the report | The values before it are not in the report. |
| The SD card lost samples | The owner makes the report | The report is not called complete. The place is in the list and red in the charts. |
| Somebody changed a file after it came | The owner makes the report | The report names the file. |
| A file before the chosen time has changed, and nothing in it is from that time | The owner makes the report | The report names the file. It may have had samples from that time. |
| A recording from before this version | The owner makes the report | The board is not known. Everything else is there. |

## Decisions

- The report covers a time, and not only one file. A long recording is many files, one for each collection.
- The CSV table has every sample. The report does not repeat it.
- The lines for a name, a signature and a date are empty. The monitor knows no users, so it can't say who looked at the report.

## Open questions

- Limits, alarms and who confirmed them belong in a report too. They join when the alarms on values are approved.
- Would a customer need a report by itself, at the end of each batch?
