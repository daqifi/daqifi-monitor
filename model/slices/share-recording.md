---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Web
status: draft
version: 1
covers: list-links, end-link
---

# Share a recording

The owner wants to show one recording to somebody who has no board, no program and no password. The owner makes a link on the web version, or saves a page as a file.

## Invariants

- INV-081 — A link opens one recording, for whoever has it, until the date that the owner chose or until the owner ends it. Everything else still needs the password. No recording is shared without a request of the owner.
- INV-097 — A link stays with the recording that the owner chose. If another recording gets its name, the link has ended, and it never shows the new one.
- INV-082 — Show a link once, and keep only its hash. List the links that work, so that the owner can end each one.
- INV-084 — A saved page is one file that opens without a connection. It has the pictures, and says that it does not hold every sample.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A recording is on the web version | The owner makes a link for 7 days | Show the link. A visitor sees the recording without a password. |
| A link works | The owner ends it, or 7 days pass | Say that the link has ended. |
| A link works | Another recording comes with the same name | Say that the link has ended. Show nothing of the new recording. |
| A visitor has a link | The visitor asks for another recording | Ask for the password. |
| The owner has no server | The owner saves a page | Get one file that can go into an email. |

## Open question

Where does a shared recording live? Here it stays on the server of the owner, and DAQiFi keeps nothing. A place that DAQiFi runs would work without a server of the owner. It also needs accounts, limits, a way to remove a file, and rules for the data of others.
