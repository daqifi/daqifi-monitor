---
schemaVersion: 1
pattern: state-view
swimlane: Board → Owner
status: draft
version: 1
---

# Show the board

Answer one question: is the board well? The owner can be far away and reads this on a phone.

## Invariants

- INV-008 — Show a problem with the time of the last contact. Never show an old state as the state of now.
- INV-009 — Report one loss of contact once in the list of events, and not at each look.
- INV-094 — Tell a board that is silent from one that answers with an error. Show the error of the board.
- INV-010 — Refuse a request that another site sends through the browser of the owner, and a request under an unknown host name.
- INV-011 — Listen on this computer only. Other devices come in through Tailscale.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board answers | The owner opens the page | Show that it is online, its battery and the free space of the card. |
| The board does not answer for three looks | The owner opens the page | Show that it is offline and when it was seen last. Show one problem in the list of events, with what the owner can check. |
| The board answers the question for its state with an error | The owner opens the page | Show the error. Do not say that the board sent nothing. |
| The owner has another site open | That site sends a request to stop the recording | Refuse it. |

## Decision

The page has no password. Everyone whom the Tailscale network lets through can open it, start and stop. In a shared network, the owner limits the access there. The web version has a password ([Log in](log-in.md)).
