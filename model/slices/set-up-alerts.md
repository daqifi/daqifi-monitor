---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Recording
status: draft
version: 1
covers: show-alert-settings
---

# Set up the alerts on the page

The owner enters the address for messages on the page. Before, that needed a command line with the rights of an administrator, and on a Mac a restart of the monitor.

## Invariants

- INV-119 — Send a test message to a new address first. If it does not go out, say so and keep the settings as they were. A new address holds from now on, without a restart, and also after one.
- INV-120 — Show only the name of the server that gets the messages, never the whole address. Whoever has the address can send messages there.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| No alerts are set up | The owner enters an address that works | Send the test message, keep the address, and send the next alert there. |
| Alerts go to one address | The owner enters another one that refuses the test | Say why, and go on with the first address. |
| Alerts are set up | The owner turns them off | Forget the address, and send nothing. |

## Limits

A trouble that began before the address was set up sends no alert of its own. Its end does.

Whoever can open the page can change the address, as with everything else on it ([Show the board](show-board.md)). The web version has its own address, from its setup.
