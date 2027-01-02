# Get started

You need a DAQiFi Nyquist with firmware 3.10.0 or newer, an SD card (FAT32) in it, and a computer that stays on beside it. A Raspberry Pi is enough.

## 1. Install it

Take the file for your computer from [Releases](https://github.com/daqifi/daqifi-monitor/releases). Nothing else has to be installed.

| Computer | File |
| --- | --- |
| Windows 10 or 11 | `DAQiFi-Monitor-…-windows.exe` |
| Mac with an Apple chip | `DAQiFi-Monitor-…-mac-arm64.zip` |
| Mac with an Intel chip | `DAQiFi-Monitor-…-mac-x64.zip` |
| Raspberry Pi with a 64-bit system | `daqifi-monitor_…_arm64.deb` |
| Ubuntu or Debian on a PC | `daqifi-monitor_…_amd64.deb` |

### Windows

Open the file and follow the steps. The installer has no signature yet, so Windows can show "Windows protected your PC". Choose "More info", then "Run anyway".

The monitor runs as a service. It starts with the computer, before anybody logs in.

### Mac

1. Unpack the file.
2. Open Terminal. Type `sh` and a space, drag `install.command` into the window, and press Return.

If macOS asks for access to the local network, allow it. The monitor needs it for boards on WiFi.

The monitor starts at each login and keeps the Mac awake. After a restart of a Mac with FileVault, nothing runs until someone logs in.

### Raspberry Pi and Linux

In a terminal, in the folder of the file:

```sh
sudo apt install ./daqifi-monitor_*.deb
```

The monitor starts with the computer. If your system suspends by itself, turn that off in its settings. The monitor does not run on a Raspberry Pi 1, Zero or Zero W, or on a 32-bit system.

A Raspberry Pi without a screen has the page too. Open it on another computer with this command, and keep the window open:

```sh
ssh -L 8787:localhost:8787 pi@raspberrypi.local
```

## 2. Connect the board

1. Connect the board to the computer with a USB cable. [WiFi works too](../README.md#use-a-usb-cable-if-you-can), but the cable is safer.
2. Close other programs that use the board.
3. Open <http://localhost:8787>.
4. Choose "Find boards" and then your board.

## 3. Record

1. Choose the inputs, the samples per second and how often to collect the files.
2. Choose "Start recording".
3. Choose "Collect now" after a minute. The recording appears in the list, with its charts.

If it says "Complete", no sample is missing, except at most the last second. You can leave.

To see °C or bar in place of volts, open "Sensors" and [give the input a name and a unit](sensors.md).

To look after a second board, open "Add another board" at the end of the page. All boards are then in a list at the top.

## 4. Open the page from anywhere

Install [Tailscale](https://tailscale.com) on the computer and on your phone, with the same account.

The page has no password, and whoever can reach it can also stop a recording. If other people are in your Tailscale network, first [limit the access](https://tailscale.com/kb/1018/acls) to your own devices. On the computer, run:

```sh
tailscale serve --bg 8787
```

Open the address that it prints on your phone.

In a shared network, check from the account of someone else that the page does not open. Do not use `tailscale funnel`, which makes the page public.

## 5. Get a message when something is wrong

You need a webhook address, for example [from Slack](https://api.slack.com/messaging/webhooks). On the computer of the monitor, open <http://localhost:8787>, open "Messages when something is wrong", enter the address and choose "Send a test and save". A test message has to arrive.

You can't change the address from another device. With version 0.4.0, on a computer without a screen, or for a server in your own network, use the command line. The command asks for the address:

| Computer | Command |
| --- | --- |
| Windows, in a Command Prompt that you opened with "Run as administrator" | `"C:\Program Files\DAQiFi Monitor\daqifi-monitor" --alerts` |
| Mac | `"$HOME/Library/Application Support/DAQiFi Monitor/app/Daqifi.Monitor" --alerts`, then `launchctl kickstart -k gui/$(id -u)/com.daqifi.monitor` |
| Raspberry Pi and Linux | `daqifi-monitor --alerts` |

## Where things are

| Computer | Recordings and settings | Log |
| --- | --- | --- |
| Windows | `C:\ProgramData\DAQiFi Monitor` | Event Viewer, Windows Logs, Application |
| Mac | `DAQiFi Monitor` in your home folder | `~/Library/Logs/DAQiFi Monitor.log` |
| Raspberry Pi and Linux | `/var/lib/daqifi-monitor` | `journalctl -u daqifi-monitor` |

## Update or remove it

To update, install the newer file in the same way. A recording to the SD card goes on during the update.

To remove it, use "Installed apps" on Windows, `uninstall.command` on a Mac, and `sudo apt remove daqifi-monitor` on Linux. The recordings stay on the computer.

### Windows says that the data folder is there already

On Windows, a new installation takes over the folder from an earlier one, with its recordings and settings. If other users can change something in that folder, or if it has a link to another place, the installer stops and changes nothing.

1. Rename `C:\ProgramData\DAQiFi Monitor`, for example to `DAQiFi Monitor old`. Don't delete it.
2. Start the installer again.
3. In a Command Prompt that you opened with "Run as administrator", run `net stop DAQiFiMonitor`.
4. Copy, and don't move, what you know from the old folder to the same place in the new one: your files in `recordings`, and the settings beside that folder. Leave out links and files that you don't know.
5. Run `net start DAQiFiMonitor`, and look at the page for your recordings.
