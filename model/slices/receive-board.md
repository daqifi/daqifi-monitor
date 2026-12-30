---
schemaVersion: 1
pattern: translation
swimlane: Board → Board
status: draft
version: 1
covers: show-found-boards
---

# Receive a board that connects by itself

The board opens a connection to the server and keeps it. The monitor sends the same commands over it as over a connection of its own, so recordings, collections and the card work the same.

## Invariants

- INV-064 — Let a board in only after it proved that it has the key, and prove the same to the board before the first command. The key itself is never sent, and a recorded login does not work again.
- INV-065 — The port for the board has nothing else: no page and no data. Only this computer reaches it, so a proxy with HTTPS has to stand in front.
- INV-066 — A board that comes again replaces its earlier connection.
- INV-067 — When a conversation broke off, end the connection. Never take the rest of it for an answer.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board is connected | The owner searches for boards | Show "The board that calls in". |
| The owner chose this board | A recording is collected | Copy the file over the connection of the board. |
| The board is not connected | The monitor looks at it | Say that the board has not connected yet. Try again at the next look. |
| Someone without the key connects | The login fails | Close the connection. Send no proof. |
| The board restarted, and the old connection looks alive | The board connects again | Use the new connection. |
| The computer can't save a part of a file, for example because its disk is full | The board still sends the rest | Close the connection. |
| A download broke off | The rest of the file could still arrive | Close the connection. The board comes again after some seconds. |

## Limits

- One key and one board.
- The firmware for this is a draft. Tests use a program that follows it, and the draft code itself on a computer.

## Open questions

- [ ] May the board be on the public internet with this login, or must it wait for the review of the login in the firmware?
- [ ] The page has no password, so on a server it needs Tailscale. Must the web version get the buttons of the monitor?
