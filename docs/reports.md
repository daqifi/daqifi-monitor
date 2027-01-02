# Make a report of a recording

A report is one PDF that you can print, sign and keep with a batch or a test.

1. Find the recording in the list and choose "Report".
2. Choose what the report is about: this recording, all recordings with the same name, or all recordings in a time. A long recording is many files, one for each collection, so for a whole batch choose its name or its time.
3. Choose "Make the report", then "Save the report (PDF)". A long recording can take some minutes.

The web version has the button too.

## What is in it

| Part | What it says |
| --- | --- |
| At the top | The time, the rate, the number of samples, the board with its serial number and firmware, and if anything is missing |
| Inputs | The lowest, highest and mean value of each input, with the [setup of its sensor](sensors.md) and the day of its calibration |
| Values over time | A chart of each input. It keeps the lowest and highest value of each moment, so a short peak stays visible. |
| Alarms | Each time at which a sensor was outside its [limits](sensors.md#alarms), with the farthest value, and who confirmed it. Before that, the limits with which the monitor compared the values, and from when to when |
| Time without samples | When samples are missing, and if the board lost them or the time lies between two files. The 20 longest are listed. |
| Files | The SHA-256 checksum of each original file |
| Review | Lines for a name, a signature and a date |

## Check a file against its report

Save the file with "Original". Then calculate its checksum and compare it with the one in the report:

| Computer | Command |
| --- | --- |
| Windows, in PowerShell | `Get-FileHash FILE` |
| Mac | `shasum -a 256 FILE` |
| Linux | `sha256sum FILE` |

The same checksum means the same file. The monitor also compares each file with what came from the board, and the report names a file that has changed.

## What it does not do

- It does not say that a process, a sensor or the computer meets a standard or a regulation. It shows what the files contain.
- It does not say that all values were good. The monitor has alarms only from times in which you had set a limit. The name beside a confirmation is what somebody wrote on the page.
- A report from the web version has the alarms as the monitor sent them last, and it says when that was. You confirm an alarm on the page of the monitor, not on the web version.
- The PDF itself has no digital signature. Somebody with the right program can change it. The checksums are about the original files.
- Digital inputs are recorded and not in the report. The CSV table has them.
- Names in Latin, Greek and Cyrillic letters are shown. Other letters, such as Chinese, appear as boxes.
- The times come from the clock of the computer at the start of the recording, and from the clock of the board after that. The report writes the time zone of the computer that made it.
- Recordings from before this version do not name their board or their limits. If the computer stopped during a recording without the card, that file names no limits either.
