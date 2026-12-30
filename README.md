# DAQiFi Monitor

Records on a DAQiFi Nyquist board, and brings the recordings to you wherever you are.

The board writes to its own SD card, so a recording goes on when the network fails. A small program on a computer collects the files, over a USB cable or the network. You open its page on your phone or on another computer.

This is an early version. [What we know](docs/evidence.md) says what was tested.

## Start it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), or its ASP.NET Core runtime for the packaged version, and a board with firmware 3.10.0 or newer and an SD card (FAT32). Connect it with a USB cable if you can, or over WiFi.

```sh
dotnet run --project src/Daqifi.Monitor -- --demo   # a look at it, with a simulated board
dotnet run --project src/Daqifi.Monitor             # with your board
```

Open <http://localhost:8787>, choose "Find boards" and connect. Recordings and settings are in the folder `DAQiFi Monitor` in your home folder.

On a Mac, `start.command` of the packaged version starts it and keeps the Mac awake until you close the window. To have it start at each login, install it. In Terminal, in the unpacked folder:

```sh
sh install.command     # also updates it; uninstall.command takes it away
```

It needs a login: after a restart of a Mac with FileVault, nothing runs until someone logs in.

## Use a USB cable if you can

With firmware 3.10.0, the SD card can have write errors while the WiFi module of the board has power. On a cable, the monitor turns the module off during a recording. The board is then not in the network until you stop the recording or cut its power.

Over WiFi only, the module has to stay on. The monitor notices a card that fails, but it can't prevent it.

## When the card fails

The board goes on sampling when its card takes nothing, so it looks healthy. The monitor compares its counters every minute. When the card fails, it copies what is there, opens the card anew and starts the next file. After three failures, or after the first one without a USB cable, the samples come straight to the computer for an hour, and then the card gets another try.

Each recording is checked for gaps. "Complete" means that no sample is missing, except at most the last second.

To get a message when something is wrong, run this once, and then start the monitor again:

```sh
dotnet Daqifi.Monitor.dll --alerts   # asks for a webhook address, for example of Slack
```

The computer itself can't tell you that it has no power or no internet. The web version can.

## Use it from anywhere

The page is only on the computer that runs the monitor, and it has no password. [Tailscale](https://tailscale.com) brings it to your other devices, and to nobody else:

```sh
tailscale serve --bg 8787
```

It prints an address that ends in `.ts.net`. Open it on a phone that is signed in to the same Tailscale account. Do not use `tailscale funnel`, which makes the page public.

## Use it without Tailscale

The web version is the same program on a server. The monitor sends its state and its recordings there, and you open the page with a password. It shows, but does not control the board. It sends an alert when a recording should run and something is wrong for 15 minutes, also when the computer beside the board has no power.

On the server, set it up and start it:

```sh
dotnet Daqifi.Monitor.dll --web-setup                       # asks for a password, shows the key
dotnet Daqifi.Monitor.dll --web --name monitor.example.com
```

With `--name`, it listens on port 8788 for other computers. Put a proxy with HTTPS in front of it, and let only that proxy reach the port. Without `--name`, only the server itself can open the page.

On the computer beside the board, run this once and give it the key. Then start the monitor again:

```sh
dotnet Daqifi.Monitor.dll --link https://monitor.example.com
```

This is a first version. It has not run on a public server yet.

## Share a recording

"Share" at a recording gives you a page as one file. It opens in any browser, and you can send it by email. It has the pictures, but not every sample.

On the web version, you can also make a link for some days. Whoever has it sees that recording without a password, and can save its samples. You can end a link at any time. The recording stays on your server.

## What to expect

- The board can't record and send a file at the same time. A collection stops the recording, copies the file and starts the next one. The page says how long the pause will be.
- During a recording you see the state of the board, but not its readings. They come with the next collection.
- Without a network the board goes on recording to its card. The monitor collects the file when the board is back. A recording without the card ends when the connection does.
- After a restart of the board, the monitor starts the recording again. After a restart of the computer it does so too, unless the board still records. Then it can't prove that this is its own recording, so the recording goes on and the page asks you.
- A file counts as collected only if the board sent all of it. Nothing on the SD card is deleted or written over.
- The monitor fetches its own files by name. It reads the list of the card only when you ask: with many files, that list can come cut off over WiFi, and a board has stopped answering after one.
- The monitor leaves the board alone while another program streams from it.

## Work on it

Read [AGENTS.md](AGENTS.md) first. [model/slices](model/slices/) has the rules of each step, and [model.svg](model/model.svg) shows how they fit together.

```sh
dotnet test
```

No test needs a board. `src/Daqifi.Monitor/Simulation/SimulatedBoard.cs` follows the rules of firmware 3.10.0. `MonitorEngine` decides what happens and when, `Boards/Board.cs` has the commands of the board, and `Recordings/RecordingLibrary.cs` keeps the files. Files are read and exported with [Daqifi.Core](https://github.com/daqifi/daqifi-core).
