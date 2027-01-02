---
schemaVersion: 1
pattern: state-change
swimlane: Library → Owner
status: draft
version: 1
---

# Delete a month

Make room on the disk without looking for the right files in a folder. Measurements can't be made again, so nothing goes that the owner did not see named.

## Invariants

- INV-194 — Delete only after a question that names the number of files, their first and last day, and their size. Delete exactly these files. If any file of the month came, went or changed since the question, delete nothing and say so. Before the first file goes, read all of them and compare them with the checksums from their arrival. The owner sees how far this is and can cancel it.
- INV-195 — Keep the month in which a running recording is now, also after a stop that did not reach the board. In every other month, keep a file that is still to be copied, or is not checked for gaps yet. The question says how many files stay.
- INV-196 — Delete nothing on the SD card. The monitor does not copy a deleted file again by itself.
- INV-197 — Delete only from the page on the computer of the monitor. Another device can look at the recordings and copy them.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| July has 31 files, and nothing records | The owner chooses "Delete" at July | Ask: 31 files, from July 1 to July 31, 31 MB. |
| The question is open | The owner says no | Change nothing. |
| The same | The owner says yes | Read all 31 files. Then delete them with what the monitor knows of them, and write it into the list of events. |
| A file of July came while the question was open | The owner says yes | Delete nothing. Ask the owner to look again. |
| A recording runs since June, and it is August | The owner deletes July | Delete the files of July. The recording goes on. |
| The same | The owner deletes August | Delete nothing, and say that a recording is running in this month. |
| The monitor reads the files | The owner cancels it, or closes the page | Delete nothing. |
| Another program reads one of the files and does not let it go | The owner says yes | Delete the others, and say that one is left. |
| Somebody replaced a file in the folder while the question was open | The owner says yes | Delete nothing. |
| A program for copies put other bytes of the same size into a file, and its old times back | The owner says yes | Delete nothing, and name the file. |
| The owner copied a later part of a recording alone, and the rest is still to come | The owner deletes the month | Keep the part until the whole recording is here. |
| The owner looks from a phone | The page opens | Show no "Delete". |

## Decisions

- The maintainer wants this on the page (2027-01-02). The rules here wait for a review.
- The page does not ask for a ZIP first. A ZIP that was saved earlier can lack a file that came later.
- The copies on a server with the web version stay. The server does not hear that a file was deleted here.
- The question comes at once and compares only the sizes and the times of the files. To read a month of files can take minutes, so that comes after the owner's yes.
- The check counts for one minute and for one deletion, whatever the clock on the wall does. When another check begins, also from another page, no earlier one counts any more.

## Limits

The monitor compares sizes and times once more when it deletes. It can't notice a file that a program changes after the monitor has read it, if the size and all times stay the same.

Files that were not sent to a server or to InfluxDB before are not sent any more.

The owner can copy a deleted file from the card again, as long as the card has it.
