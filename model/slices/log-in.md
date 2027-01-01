---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Web
status: draft
version: 1
---

# Log in

The web version is open to the internet, so a password protects everything but the form that asks for it.

## Invariants

- INV-054 — Without a login, show no state, no recording and no hint if a recording exists.
- INV-055 — After 10 wrong passwords in a minute, refuse each password until the minute is over. Someone who is logged in stays logged in. Refuse a login of more than 64 KB.
- INV-056 — Scripts and other sites can not read or use the cookie of the login. It ends after 30 days or at the logout.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The owner is not logged in | The owner opens the page | Ask for the password. |
| The password is wrong | The owner sends it | Say so, and show nothing else. |
| Someone tries many passwords | The 11th comes within a minute | Refuse it, also if it is right. |
| The server started again | The owner opens the page | Ask for the password again. |

## Limits

There is one owner and one password. Someone who keeps trying can keep the owner from logging in, but gets no data.
