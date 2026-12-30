---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
covers: show-board-key
---

# Set up the door for a board

With new firmware, a board can connect to a server by itself. Then no computer is needed beside it. The owner makes a key on the server and sends it to the board once, over USB.

## Invariants

- INV-063 — Make a random key of 256 bits at each setup. The old key stops working. Only the owner of the computer account can read the file with the key.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A server without a key | The owner starts the monitor with `--door` | End, and say how to make a key. |
| A server | The owner runs `--door-setup` | Show the key inside the command that the board needs. |
| A board has the old key | The owner runs the setup again | The board can't come in until it has the new key. |

## Decision

The key is stored so that the monitor can read it, unlike the key of the web version. Both sides calculate with it, and a hash would not be enough.
