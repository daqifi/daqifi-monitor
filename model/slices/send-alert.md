---
schemaVersion: 1
pattern: automation
swimlane: Watchman → Web
status: draft
version: 1
covers: watch-from-the-web
---

# Send an alert

Nobody looks at the page every hour. The server watches the reports, so an alert also comes when the computer beside the board has no power.

## Invariants

- INV-059 — Alert if a recording should run, and for 15 minutes the monitor is silent, the board is out of reach or the board does not record.
- INV-060 — Send one message for each trouble, and one when it is over. A restart of the server sends no second one.
- INV-061 — If a message can't be sent, try again until it can or the trouble is over.
- INV-062 — Send no alert after the owner stopped the recording.
- INV-141 — Alert at once if the disk of the computer has less room than the recording needs for a day, and when it has room again.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A recording runs | The computer beside the board loses its power | After 15 minutes, send that the monitor is silent. |
| The board is out of reach | It comes back after an hour | Send that all is well again. |
| The owner stopped the recording | The owner turns the computer off | Send nothing. |

## Decision

The message goes to a webhook as `{"text": "…"}`. Slack and many other services accept that.
