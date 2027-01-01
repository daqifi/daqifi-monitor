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
- INV-121 — Change the address, or turn the alerts off, only from a page on the computer of the monitor itself. On other devices, show where the alerts go and refuse a change: whoever may look at a recording must not be able to silence its alerts.
- INV-122 — Send to an address from the page only if it is on the internet, at the test and at each alert. An address in a private network needs the command line of this computer. Use no proxy for an address from the page, because a proxy looks the name up itself. Count a redirect as an error, because the message would not arrive.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| No alerts are set up | The owner enters an address that works | Send the test message, keep the address, and send the next alert there. |
| Alerts go to one address | The owner enters another one that refuses the test | Say why, and go on with the first address. |
| The page is open on a phone, through Tailscale | Somebody sends a new address or turns the alerts off | Refuse it, send nothing and keep the address. |
| The new address answers with a redirect | The owner saves it | Say why, and go on with the first address. |
| Alerts are set up | The owner turns them off | Forget the address, and send nothing. |

## Limits

A trouble that began before the address was set up sends no alert of its own. Its end does.

A request counts as one from another device if it comes under another name than `localhost` or has a header of a proxy. Tailscale adds such a header to each request. A proxy of the owner that adds none makes its visitors look like this computer.

Everyone with an account on the computer of the monitor can change the address. On a computer without a screen, `--alerts` does it.

In a network that reaches the internet only through a proxy, the page can't set up the alerts. `--alerts` uses the proxy of the computer.

The web version has its own address, from its setup.
