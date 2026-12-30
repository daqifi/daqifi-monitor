# What we know, and from where

**No part of the monitor has run with a real board yet.**

## The monitor, with the simulated board only

- On 2026-12-28, all tests passed on Linux. They run whole visits against a simulated board on a TCP port.
- The page was opened in Chromium, at the size of a phone and of a computer.
- Three files that two real boards recorded were read, charted and exported. The simulated board served them. They are not in this repository, because they contain a serial number.

## The web version, on one computer only

- On 2026-12-28, a monitor with the simulated board sent its state and a recording to a web version on the same computer. The file arrived without a difference.
- Tests cover the login, a wrong key, damaged files, a server that was off, and the alerts.
- It has not run on a public server, behind a proxy or with a real webhook.

## From the firmware source, version 3.10.0

- During a recording to the card, the board answers only questions about its state. It refuses the list of files, the free space and a download.
- A download with a tag tells its length first and `OK` with the same number at its end. Files of 1,000,000,000 bytes or more can't be sent this way.
- A folder holds up to 64 files. The next ones go to `P001`, and so on to `P064`. The board refuses a start when all are full.
- The board serves one TCP client. It closes a second one and keeps the first.

## From tests that others ran

- The firmware bench copied 32 of 32 files over WiFi without a wrong byte, at about 290 KB per second (firmware issue 1260).
- A board with firmware 3.9.1 cut a long list of files over WiFi and then stopped answering (daqifi-app issue 857).
- WiFi can stall during a recording to the card (firmware issues 881 and 1234).

## Not known yet

- How long a real collection pauses a recording.
- Whether a board stays reachable for a week.
- Whether the search for boards works on a Mac that has not allowed the local network.

## A board that connects by itself

Checked on 2026-12-28, on one computer and with the simulated board:

- The draft code of the firmware (`DialOut.c`) logged in, a recording of 3 seconds at 1,000 Hz arrived byte for byte, and after a break the code came again by itself. To repeat it, build `run_dial_out_client` in `tests/host` of the firmware and set `FIRMWARE_CALLER` to its path before `dotnet test`.
- The same code read the list of the card through nginx, over TLS 1.2 with `DHE-RSA-AES128-GCM-SHA256`. A helper program (socat) did the TLS in place of the WiFi module.

Not checked: a real board, its WiFi module, a public server and a certificate of a public authority.
