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

If macOS asks for access to the local network, allow it. The monitor needs it for boards on WiFi. You can change this later in System Settings, Privacy & Security, Local Network.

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

### Try it without a board

The installed program has a simulated board. In a terminal, on Windows in a Command Prompt:

| Computer | Command |
| --- | --- |
| Windows | `"C:\Program Files\DAQiFi Monitor\daqifi-monitor" --demo` |
| Mac | `"$HOME/Library/Application Support/DAQiFi Monitor/app/Daqifi.Monitor" --demo` |
| Raspberry Pi and Linux | `daqifi-monitor --demo` |

Open <http://localhost:8790>. The demo has its own folder and runs beside the real monitor, until you press Ctrl+C. With version 0.6.0 or older, add `--port 8790` to the command.

## 2. Connect the board

1. Connect the board to the computer with a USB cable. [WiFi works too](../README.md#use-a-usb-cable-if-you-can), but the cable is safer.
2. Close other programs that use the board.
3. Open <http://localhost:8787>.
4. Choose "Find boards" and then your board.

## 3. Record

Is the wiring right? Open "Check the inputs" to see what each input measures now.

1. Choose the inputs, the samples per second and how often to collect the files.
2. Choose "Start recording".
3. Choose "Collect now" after a minute. The recording appears in the list, with its charts.

For some seconds it says "Being checked for gaps". If it then says "Complete", no sample is missing, except at most the last second. You can leave.

To see °C or bar in place of volts, open "Sensors" and [give the input a name and a unit](sensors.md).

To hand a recording to somebody, or to keep it with a batch, [make a report](reports.md).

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

To also hear when a measured value is wrong, [set an alarm for its sensor](sensors.md#alarms).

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

The recordings of the first board are in the folder `recordings` there, and those of each other board in `boards/2/recordings`, `boards/3/recordings` and so on.

## Make room on the disk

The monitor never deletes a recording by itself. One input at 10 samples per second needs about 4 GB a year, and 8 inputs at 1,000 samples per second need about 2 GB a day. The form for a new recording shows the number for your choice. The monitor tells you when the room is enough for less than a day.

The page shows how much room the recordings of each month take, and how much is free.

To delete a month for good, open the page on the computer of the monitor and choose "Delete" at the month. The monitor asks first, with the number of files, their days and their size. Then it reads all these files once, to be sure that they are still the recordings that came. For many gigabytes this takes some minutes, and you can cancel it. It keeps the month in which a recording is running, and files that it still needs. Files on the SD card and on your server stay.

To keep the recordings on another disk instead:

1. Connect another disk, and make a folder for the month there.
2. Open the folder `recordings`. The name of a file has the date and time of its start: `log_20260131_140000.bin` began on January 31, 2026, at 14:00. So the files of that month begin with `log_202601`.
3. Move them to the other disk, also those that end in `.info.json` and `.preview.json`. Leave the files of the current recording.

Don't delete a month only because you have a ZIP of it. "Save as ZIP" makes a copy for a backup or for somebody else. A recording that came from the board later is not in it.

You don't have to stop the monitor. The page shows the change within seconds.

To see old recordings on the page again, put its files back into the folder, from the other disk or from a ZIP. Without its `.info.json`, a recording is not on the page.

If you use the web version, take a recording away on this computer first and then on the server. In the other order, the monitor sends it to the server again. Files on the SD card stay as they are.

## Update or remove it

To update, install the newer file in the same way. A recording to the SD card goes on during the update. Then load an open page again in the browser.

To remove it, use "Installed apps" on Windows, `uninstall.command` on a Mac, and `sudo apt remove daqifi-monitor` on Linux. The recordings stay on the computer.

### Windows says that the data folder is there already

On Windows, a new installation takes over the folder from an earlier one, with its recordings and settings. If other users can change something in that folder, or if it has a link to another place, the installer stops and changes nothing.

1. Rename `C:\ProgramData\DAQiFi Monitor`, for example to `DAQiFi Monitor old`. Don't delete it.
2. Start the installer again.
3. In a Command Prompt that you opened with "Run as administrator", run `net stop DAQiFiMonitor`.
4. Copy, and don't move, what you know from the old folder to the same place in the new one: your files in `recordings`, and the settings beside that folder. Leave out links and files that you don't know.
5. Run `net start DAQiFiMonitor`, and look at the page for your recordings.
