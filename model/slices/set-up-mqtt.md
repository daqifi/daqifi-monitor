---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Recording
status: draft
version: 1
covers: show-broker
---

# Set up MQTT

The owner names an MQTT broker that gets the state of the boards, for example the one of Home Assistant.

## Invariants

- INV-138 — Take the address, the name and the password only from the command line of this computer. Connect first. If the broker does not accept it, say why and keep the settings as they were. Never show the password on the page or in the log.
- INV-139 — Only send. Subscribe to nothing, so no message can change anything here.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| Nothing is set up | The owner runs the monitor with `--mqtt` and gives a name and a password that work | Keep the settings. Send from the next start of the monitor. |
| A broker is set up | The owner gives a wrong password | Say why, and go on with the earlier settings. |
| Something at the address takes the connection and says nothing | The owner enters it | Refuse it after half a minute, and name TLS as the thing to check. |
| The broker takes the name and the password, but does not let this user write | The owner enters them | Refuse it, and name the topics to allow. |
| The broker lets this user write everywhere but for Home Assistant | The owner enters them | Accept it, and say that Home Assistant will not find the boards. |
| The broker knows only MQTT 3.1.1 | The owner enters it | Accept it. Such a broker can't say that it refuses a message. |
| The address has no TLS and is not on this computer | The owner enters it | Accept it, and say that the password crosses the network without encryption. |
| The broker has a certificate from a private authority that this computer trusts | The owner enters an address with `mqtts://` | Accept it, also if nobody can tell whether the certificate was revoked: a private authority often has no place to ask. |
| The certificate is expired, revoked or for another name, or its authority is not trusted here | The owner enters the address | Refuse it, and name the certificate as the reason. |
| A broker is set up | The owner gives an empty address | At the next start, take the boards out of Home Assistant and out of the broker. Then forget the settings. |
| The broker refuses to forget the boards | The monitor takes them out | Say on the page which topics to allow, and try again until it works. |
| The monitor still takes its boards out of the old broker | The owner sets up another one | Keep the new settings. Send there from the next start of the monitor. |
