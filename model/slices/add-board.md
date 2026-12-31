---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
---

# Add a board

One computer looks after several boards: some on USB cables, some in the network. Each one records what its owner asked it to.

## Invariants

- INV-105 — Give each board its own settings, recordings, events and looks. A board that is silent or sends a long file never holds up another one.
- INV-106 — Keep the first board where a version for one board has it. An older version goes on with that board and leaves the others alone.
- INV-107 — Refuse a board that is here already, also at another address. Say its name.
- INV-108 — When a board can't be added, keep nothing of it and change nothing at the others.
- INV-109 — During a search, let the looks at the boards on USB wait. Never let a search get between the monitor and a board.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| One board records | The owner adds a second one | Show both. The first one records on. |
| A board is here over USB | The owner adds its network address | Refuse, and say that it is here already. |
| Nothing answers at the address | The owner adds it | Say so. Show the same boards as before. |
| Two boards have changed their USB sockets | Both looks failed three times | Find each one by its serial number. |
| Two boards record | One loses its power | Record and collect at the other one as before. |

## Names

The owner can give each board a name of up to 40 characters. Without one it is "Board 1", "Board 2" and so on. The monitor never uses a number again.

## Files

The first board stays in `monitor.json` and `recordings`. Each further board has a folder of its own under `boards`, with files of the same names. Two boards can give a file the same name, so they can't share a folder.

## Open question

- Should one recording run on several boards at once, with one start? Each board has its own clock, so their samples are not taken at the same moment. I recommend to leave it out until someone needs it.
