---
schemaVersion: 1
pattern: state-view
swimlane: Library → Owner
status: draft
version: 1
---

# Find an earlier recording

Answer two questions after months of use: where is the recording of that day, and what takes the space? A year with a file each hour is 8,760 files, and the page shows the last 8.

## Invariants

- INV-186 — Put each recording into the month and the day in which it began, by the clock where it was recorded, as in its name. Another time zone of the browser or of a server changes nothing. If the browser is in another one, show the time at the place of the recording too.
- INV-183 — Show the number and the size of the recordings of each month, and the free space of the computer that has them. Count each recording once.
- INV-184 — Give a month as one ZIP file with every original file of it, byte for byte, and with what the monitor knows of each. If one is not exactly as it arrived, also because it changes at that moment, break the download off. Never hand over a ZIP that looks whole and is not.
- INV-185 — The files of a ZIP can go back into the folder of the recordings, and the page then shows them as before.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A year of recordings | The owner opens the page | Show the last 8, and below them one line for each month with its number and size. |
| The same | The owner opens July | Show the recordings of July, with their charts, tables and originals. |
| The same | The owner goes to July 4 | Show the recordings that began on July 4, or say that none did. |
| A recording began on July 31 at 23:30 in Denver | The owner looks from Berlin, where it is August | Keep it in July, and show both times. |
| The owner wants a copy of a month | The owner saves it as a ZIP | Get all its files in one. Nothing is deleted. |
| A file goes away while the ZIP is made | The download runs | Break it off, so that the browser says that it failed. |

## Limits

The ZIP has the serial number of the board, as the original files have it. So a shared link does not offer it.

A ZIP is no permission to delete: a file can come from the card after it was made. So the guide tells the owner to move files, and not to delete them.

## Open question

Deleting a month on the page is not here. It would take measurements away for good, so the maintainer decides about it first.
