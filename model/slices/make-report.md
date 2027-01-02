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
- INV-198 — Show each alarm of an input in the report, if it was open while one of the chosen files ran: the limit, the farthest value, the times, why it ended, and who confirmed it when, as the list of alarms has it. An alarm is only in the reports of the recordings whose samples were compared for it, also if another one covers the same time because the clock went back.
- INV-199 — Never say that all values were inside the limits. Say that the list has alarms only from times with a limit. Say it too if this computer has no list, if a file was not read for alarms yet, if the list does not reach back to the first sample, or if the table leaves alarms out.
- INV-200 — Keep with each recording the limits with which the monitor has compared its samples, and the first and the last sample of each comparison. The report shows them. A second that did not end, or whose limit changed, was not compared. Two times with the same limit and at most 5 minutes between them are one line. Do not show a limit for a longer time in which no sample was compared with it, also if the owner had set it. If a file names no limit, say so.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A batch ran for 8 hours, in 5 files | The owner makes a report of all recordings with its name | One report, with one chart for each input over the 8 hours. |
| The chosen time begins in the middle of a file | The owner makes the report | The values before it are not in the report. |
| The SD card lost samples | The owner makes the report | The report is not called complete. The place is in the list and red in the charts. |
| Somebody changed a file after it came | The owner makes the report | The report names the file. |
| A file before the chosen time has changed, and nothing in it is from that time | The owner makes the report | The report names the file. It may have had samples from that time. |
| An alarm came during the batch, and Ana confirmed it | The owner makes the report | The table of alarms has the limit, the times, the farthest value, and Ana with the time. |
| The owner changed the limit of an oven from 200 to 250 °C during the batch | The owner makes the report | Both limits are in the report, each with its first and last sample. |
| The batch has 8 files, and the limit stayed the same | The owner makes the report | One line for the limit, from the first sample to the last one. |
| The owner set the limit after the batch | The owner makes the report | It says that the files name no limit. |
| Another recording began in the second in which this one ended, and it has an alarm in that second | The owner makes the report | The alarm is only in the report of the other recording. |
| An alarm went on from one recording into the next one, and a third one has the same times because the clock went back | The owner makes a report of each | The first two have the alarm, and the third one does not. |
| The list was full, and an old alarm that nobody has confirmed stayed while a newer one was removed | The owner makes a report about the time of the removed one | It says that alarms can be missing. |
| No limit was set | The owner makes the report | It says that the list has no alarm, and not that the values were good. |
| The owner uses the web version | The owner makes the report | The alarms are in it, as the monitor sent them last. The report says when that was. If the server has no list yet, it says that. |
| A recording from before this version | The owner makes the report | The board is not known. Everything else is there. |

## Decisions

- The report covers a time, and not only one file. A long recording is many files, one for each collection.
- The CSV table has every sample. The report does not repeat it.
- The name beside a confirmation is what somebody wrote on the page. The report says that.
- The report shows the first 100 alarms. The CSV of the page has all.
- The limits are kept in the info beside each file, and the file itself stays as it came. A file from the card gets them when the monitor has read it for alarms, a recording straight to the computer at its end.
- If the program or the computer stops during a recording straight to the computer, that file names no limit. Its alarms are in the list.
- The limits go to a server with the web version together with the file. A file with hundreds of changed limits goes without them, and its report there says that it names none.
- An alarm has whole seconds. It also keeps the names of the recordings whose samples were compared for it, so that two recordings with the same times stay apart.
- The list has room for 2,000 alarms. It keeps the time of the newest one that it removed. At a list that an older version filled, the report warns for all times before the newest alarm.
- The lines for a name, a signature and a date are empty. The monitor knows no users, so it can't say who looked at the report.

## Open questions

- Would a customer need a report by itself, at the end of each batch?
