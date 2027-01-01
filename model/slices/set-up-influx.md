---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Recording
status: draft
version: 1
covers: show-database
---

# Set up InfluxDB

The owner names a database that gets every sample.

## Invariants

- INV-132 — Take the address and the token only from the command line of this computer. Ask the database first, with a write that leaves nothing in it. If the database does not take it, say why and keep the settings as they were. Never show the token on the page or in the log.
- INV-133 — Send recordings from before the setup only if the owner says so.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| Nothing is set up | The owner runs the monitor with `--influx` and gives a token that works | Keep the settings. Send from the next start of the monitor. |
| A database is set up | The owner gives a wrong token | Say why, and go on with the earlier settings. |
| Recordings are on the computer already | The owner sets up a database and declines to send them | Send only files that arrive from now on. |
| A database is set up | The owner gives an empty address | Forget the settings and send nothing. |
| The address has no HTTPS and is not on this computer | The owner enters it | Accept it, and say that the token crosses the network without encryption. |

## Limits

A database on another computer of the same network is the usual case, and often has no HTTPS. So that is allowed here. The alerts are stricter, because their address can come from the page.
