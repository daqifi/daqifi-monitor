---
schemaVersion: 1
pattern: state-view
swimlane: Board → Owner
status: draft
version: 1
---

# Show all boards

Answer one question on a phone: does each board do what it should?

## Invariants

- INV-110 — Show each board with its name and what it does now. Mark each one that has a problem, and say how many have one.
- INV-111 — Name the board in the address of its page and in each request. Refuse a request for a board that is not here. Never do it at another board. An address without a board, as an older page or program sends it, means board 1, also after board 1 was removed. When the board of an open page is removed, say so before another one takes its place.
- INV-112 — Name the board in each alert when there are several.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| Two boards record | The owner opens the page | Show both in a list, and the first one below it. |
| One of three boards is out of reach | The owner opens the page | Say that one of three boards needs attention, and mark it. |
| The page shows the second board | The owner stops the recording | Stop only that one. |
| There is one board | The owner opens the page | Show the page as before, without a list. |

## On the web version

The web version has the same list. Its rules are in [Show the overview on the web](show-web-overview.md).
