---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Web
status: draft
version: 1
covers: keep-web-settings
---

# Set up the web version

The web version is the same program on a server. The monitor beside the board sends its data there, so the owner needs a browser and a password, and no Tailscale.

## Invariants

- INV-044 — Store the password and the key only as hashes. Show the key once, at the setup.
- INV-045 — Refuse a password of fewer than 12 or more than 1,000 characters.
- INV-046 — The monitor sends its key only over HTTPS, or to its own computer.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A server without a setup | The owner starts the web version | End, and say how to set it up. |
| The owner chose a password | The setup ends | Show the key for the monitor. |
| The setup is done | The owner runs it again | Replace the password and the key. The old key stops working. |

## Decision

The setup asks its questions on the command line of the server. A setup page would belong to whoever opens it first.
