---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Recording
status: draft
version: 1
covers: show-offer
---

# Offer values to Prometheus

The owner already has a Grafana dashboard for other machines and wants the boards on it. Prometheus asks each of its sources for values, so the monitor has to answer it.

## Invariants

- INV-125 — Offer nothing until the owner turns it on. Then answer only a request with the token, also from this computer. Show the token once, and keep only its hash. Each time the owner turns it on, there is a new token.
- INV-126 — Turn it on or off only from a page on the computer of the monitor itself. On other devices, show only whether it is on.
- INV-127 — Answer on a port of its own, which has the values and nothing else: no page, no recording and no command. Other computers reach that port only if the owner allows it.
- INV-128 — Keep the choice over a restart. If the port can't be opened, say so on the page and try again every minute. If the saved choice can't be read, keep the port closed and say so. No failure here touches a recording.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| Nothing is set up | Prometheus asks | No port is open. |
| The owner turns it on | Prometheus asks with the token | Give the values. |
| It is on | Somebody asks without the token or with an old one | Refuse it. |
| It is on | Somebody asks the same port for the page or a recording, with the token | There is nothing. |
| The page is open on a phone, through Tailscale | Somebody turns it on or off | Refuse it and change nothing. |
| Another program has the port | The owner turns it on | Say why, and keep the settings as they were. |
| Another program has the port | The monitor starts | Record as before, and open the port when it is free. |

## Limits

The port speaks HTTP without encryption. Somebody who can listen in the network can read the token and the values. With them, nobody can change anything. For a network that you share, leave it on this computer and run Prometheus there, or put a proxy with HTTPS in front.

Prometheus is a program of its own. This slice brings no dashboard into the page of the monitor.
