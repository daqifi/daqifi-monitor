![DAQiFi Monitor: record at the bench, read the results from anywhere](.github/images/readme-banner.webp)

# DAQiFi Monitor

[![Checks](https://img.shields.io/github/actions/workflow/status/daqifi/daqifi-monitor/test.yml?style=flat-square&label=checks&branch=main)](https://github.com/daqifi/daqifi-monitor/actions)
[![status: beta](https://img.shields.io/badge/status-beta-0083B7?style=flat-square)](#what-to-expect)
[![.NET: 10](https://img.shields.io/badge/.NET-10-0083B7?style=flat-square)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![License: MIT](https://img.shields.io/badge/license-MIT-0083B7?style=flat-square)](LICENSE)

**[Start it](#start-it)** · **[Use it from anywhere](#use-it-from-anywhere)** · **[What to expect](#what-to-expect)** · **[Report a problem](https://github.com/daqifi/daqifi-monitor/issues)** · **[daqifi.com](https://daqifi.com/)**

DAQiFi Monitor records on a [DAQiFi Nyquist](https://daqifi.com/) for hours or days, and brings the recordings to you
wherever you are. The board writes to its own SD card, so a recording goes on when the network fails. A small program on
a computer collects the files over USB or the network, and you open its page on your phone or on another computer.

![The page of DAQiFi Monitor: the board is recording, and a finished recording shows a chart of each input](.github/images/recordings.webp)

## What it does

- **Keeps recording.** After a restart of the board or a card that fails, it starts the recording again.
- **Checks every file.** It looks for gaps. "Complete" means that no sample is missing, except at most the last second.
- **Tells you when something is wrong.** It sends a message to Slack or another webhook.
- **Speaks °C and bar.** [Give an input a name and a unit](docs/sensors.md), for a thermistor, a 4 to 20 mA transmitter or any sensor with a straight line.
- **Tells you when a value is wrong.** [Set a limit for a sensor](docs/sensors.md#alarms), and get a message until somebody confirms it.
- **Shows your boards in Grafana.** [Prometheus reads them](docs/other-programs.md), with a dashboard that is ready to import.
- **Brings your boards into Home Assistant.** [Over MQTT](docs/other-programs.md#home-assistant-and-mqtt), also for Node-RED and other programs.
- **Gives the values to a control system.** [Over OPC UA](docs/other-programs.md#opc-ua), for example to Ignition.
- **Sends every sample to InfluxDB.** [Your database](docs/other-programs.md#influxdb) gets each recording after its file is here, with the times of the board.
- **Shares a recording.** One file with the charts opens in any browser, and you can send it by email.
- **Makes a report.** [One PDF](docs/reports.md) has the values, the charts, what is missing and a checksum of each file, with a line for a signature.

## Start it

**[Get started](docs/getting-started.md)** has the steps for Windows, Mac, Linux and Raspberry Pi, from the download to the page on your phone. You need firmware 3.10.0 or newer and an SD card (FAT32) in the board.

No board yet? [Try it with a simulated one](docs/getting-started.md#try-it-without-a-board).

## Use a USB cable if you can

With firmware 3.10.0, the SD card can have write errors while the WiFi module of the board has power. On a cable, the monitor turns the module off during a recording. The board is then not in the network until you stop the recording or cut its power.

Over WiFi only, the module has to stay on. The monitor notices a card that fails, but it can't prevent it.

## Use it from anywhere

The page is only on the computer that runs the monitor, and it has no password. [Tailscale](https://tailscale.com) brings it to your other devices. If other people are in your Tailscale network, first [limit the access](https://tailscale.com/kb/1018/acls) to your own devices, because whoever reaches the page can also stop a recording. Then run:

```sh
tailscale serve --bg 8787
```

It prints an address that ends in `.ts.net`. Open it on a phone that is signed in to the same Tailscale account. Do not use `tailscale funnel`, which makes the page public.

Your network administrator wants to know more? [All ports, and who can reach what](docs/network.md).

## Use it without Tailscale

The web version is the same program on a server. The monitor sends its state and its recordings there, and you open the page with a password. It shows, but does not control the board. It sends an alert when a recording should run and something is wrong for 15 minutes, also when the computer beside the board has no power.

On the server, a computer with Linux, install the `.deb` package and turn its own service off. Then set up the web version and start it:

```sh
sudo systemctl disable --now daqifi-monitor
daqifi-monitor --web-setup                       # asks for a password, shows the key
daqifi-monitor --web --name monitor.example.com
```

With `--name`, it listens on port 8788 for other computers. Put a proxy with HTTPS in front of it, and let only that proxy reach the port. Without `--name`, only the server itself can open the page.

A password can have 1,000 characters at most. To change it:

1. Stop the web version on the server.
2. Run `daqifi-monitor --web-setup` again, as the same user and with the same `--data` if you use it. Enter the address for alerts again too. The key changes with the password.
3. Start the web version again, and log in with the new password.
4. On the computer beside the board, run the command with `--link` again, as below, and give it the new key. The monitor has to start again to use it. Wait for the end of a recording that goes straight to the computer. One on the SD card goes on.
5. Look at the page on the server: the state of the board has to be new.

On the computer beside the board, run the command for alerts from [Get started](docs/getting-started.md#5-get-a-message-when-something-is-wrong) once, but with `--link https://monitor.example.com` in place of `--alerts`. It asks for the key.

## When the card fails

The board goes on sampling when its card takes nothing, so it looks healthy. The monitor compares its counters every minute. When the card fails, it copies what is there, opens the card anew and starts the next file. After three failures, or after the first one without a USB cable, the samples come straight to the computer for an hour, and then the card gets another try.

Each recording is checked for gaps. "Complete" means that no sample is missing, except at most the last second.

The monitor can also [send you a message](docs/getting-started.md#5-get-a-message-when-something-is-wrong), for example to Slack.

The computer itself can't tell you that it has no power or no internet. The web version can.

## Share a recording

"Share" at a recording gives you a page as one file. It opens in any browser, and you can send it by email. It has the pictures, but not every sample.

On the web version, you can also make a link for some days. Whoever has it sees that recording without a password, and can save its samples. You can end a link at any time. The recording stays on your server.

## What to expect

- The board can't record and send a file at the same time. A collection stops the recording, copies the file and starts the next one. The page says how long the pause will be.
- During a recording to the SD card you see the state of the board, but not its readings. They come with the next collection. If you record to the computer instead, [Grafana can show them live](docs/other-programs.md).
- Without a network the board goes on recording to its card. The monitor collects the file when the board is back. A recording without the card ends when the connection does.
- After a restart of the board, the monitor starts the recording again. After a restart of the computer, a recording on the SD card runs on, and the page asks you whether it is the monitor's own. On Linux you can choose at the start of a recording that the monitor goes on by itself, once the computer has its time from the network. In a rare case, with a wrong clock, it can then stop a recording of another program, and that program loses the samples that follow.
- A file counts as collected only if the board sent all of it. Nothing on the SD card is deleted or written over.
- The monitor fetches its own files by name. It reads the list of the card only when you ask: with many files, that list can come cut off over WiFi, and a board has stopped answering after one.
- The monitor leaves the board alone while another program streams from it.

## Work on it

Read [AGENTS.md](AGENTS.md) first. [model/slices](model/slices/) has the rules of each step, and [this picture](https://github.com/daqifi/daqifi-monitor/blob/model-picture/model.svg) shows how they fit together.

```sh
dotnet test
dotnet run --project src/Daqifi.Monitor -- --demo
```

The second command starts it with a simulated board, at <http://localhost:8790>. Without `--demo`, it looks after your own board at <http://localhost:8787>, for as long as the terminal is open. You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

No test needs a board. `src/Daqifi.Monitor/Simulation/SimulatedBoard.cs` follows the rules of firmware 3.10.0. `MonitorEngine` decides what happens and when, `Boards/Board.cs` has the commands of the board, and `Recordings/RecordingLibrary.cs` keeps the files. Files are read and exported with [Daqifi.Core](https://github.com/daqifi/daqifi-core).

## The DAQiFi family

| Project | What it is |
| --- | --- |
| [DAQiFi App](https://github.com/daqifi/daqifi-app) | See, record and analyze live signals on Windows, macOS, Linux, Android and iOS |
| [DAQiFi Live](https://github.com/daqifi/daqifi-live) | The same signals in a web page, with nothing to install: [live.daqifi.com](https://live.daqifi.com/) |
| **DAQiFi Monitor** (this repository) | Long recordings on the device, collected for you and readable from anywhere (beta) |
| [DAQiFi Core](https://github.com/daqifi/daqifi-core) | The .NET SDK, and an MCP server for AI assistants |
| [DAQiFi Python](https://github.com/daqifi/daqifi-python-core) | The Python library, with notebooks, Home Assistant and Node-RED |
| [DAQiFi for LabVIEW](https://github.com/daqifi/daqifi-labview) | A module for the Python Node, and VIs |
| [DAQiFi for MATLAB](https://github.com/daqifi/daqifi-matlab) | A MATLAB package to read, record and stream, and to open recordings (beta) |
| [Nyquist Firmware](https://github.com/daqifi/daqifi-nyquist-firmware) | The firmware that runs on every Nyquist |
| [Nyquist Hardware](https://github.com/daqifi/daqifi-nyquist-hardware) | Open schematics |

---

Made by [DAQiFi](https://daqifi.com/) · [Contact](https://daqifi.com/contact-us/) · [MIT license](LICENSE)
