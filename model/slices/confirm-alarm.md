---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
covers: show-alarms
---

# Confirm an alarm

Somebody says: I know, and I look after it. The messages end, and the list keeps who it was.

## Invariants

- INV-165 — Keep each alarm with its sensor and setup, limit, times, farthest value, and who confirmed it when. Nobody can change a confirmation. Refuse one that can't be written to the disk. Keep the newest 2,000 alarms, and never drop one that is open or not confirmed while another can go.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| "Oven 2" is too hot | Dana writes a name on the phone and confirms | Send no further reminder. When the value is good again, send that. |
| An alarm was over before anybody saw it | The owner opens the page | Show it until somebody confirms it. |
| Dana has confirmed an alarm | Kim confirms it on a page that is still open | Refuse, and say that Dana did it. |
| A sensor was outside hundreds of times, and nobody confirmed it | The owner opens the page | Show all that are open and the newest 30 that are not confirmed, and say how many older ones wait. The page asks every few seconds, so it must not get them all. |
| An auditor asks for last month | The owner saves the list | Give all alarms as CSV, with times in UTC. A unit such as "=1+1" gets an apostrophe in front, so that no spreadsheet takes it for a formula. |

## Limits

The name is what the person wrote. The monitor has no users, so the list proves nothing about who it really was.

The list is a file on the computer. Somebody with rights there can change it.
