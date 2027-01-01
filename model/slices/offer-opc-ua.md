---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Recording
status: draft
version: 1
covers: show-opc-ua
---

# Offer the boards over OPC UA

A factory has a control system or a historian that reads its machines with OPC UA. The owner wants the boards beside them. That program connects to the monitor, so the monitor has to answer it.

## Invariants

- INV-144 — Open no port until the owner turns it on. Then let a program in only with the name and the password, and only over an encrypted connection, also from this computer. Show the password once, and keep only its hash. Each time the owner turns it on, there is a new password.
- INV-145 — Turn it on or off only from a page on the computer of the monitor itself. Other computers reach the port only if the owner allows it. Tell each program the address that it used, so that it can go on with it. Show the fingerprint of the certificate on the page, so that a person can compare it before they trust it.
- INV-146 — Keep the choice and the certificate over a restart, so that a program that trusts the monitor goes on. If the port can't be opened, say so on the page and try again every minute. If the saved choice can't be read, keep the port closed and say so. Replace a certificate that is broken or too old. No failure here touches a recording.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| Nothing is set up | A program connects | No port is open. |
| The owner turns it on | A program connects with the name and the password, encrypted | Let it in. |
| It is on | A program connects without a name, with a wrong password, or with a connection that is not encrypted | Refuse it. |
| The page is open on a phone, through Tailscale | Somebody turns it on or off | Refuse it and change nothing. |
| It is on, and the server does not stop | The owner turns it off | Say that the port can still be open. Take no password any more, and try the stop again every minute, or when the owner does. |
| Another program has the port | The owner turns it on | Say why, and keep the settings as they were. |
| Another program has the port | The monitor starts | Record as before, and open the port when it is free. |
| A program trusts the certificate | The monitor restarts | The certificate is the same. |
| The system does not tell the addresses of the computer | A minute passes | Say so on the page. The server goes on with the addresses that it knows, and the recording goes on. |
| The computer gets a new address in its network | A minute passes | Programs reach the server at the new address. |

## Limits

The monitor accepts the certificate of every program, because the password decides who comes in. So the owner has nothing to accept in the monitor. The person who sets up the other program accepts the certificate of the monitor there, once.

The certificate is made on this computer and is valid for 20 years. No authority has signed it.
