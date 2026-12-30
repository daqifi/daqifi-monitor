# DAQiFi Monitor

Records on a DAQiFi Nyquist board, and brings the recordings to you wherever you are.

The board writes to its own SD card, so a recording goes on when the network fails. A small program on a computer in the same network collects the files. You open its page on your phone or on another computer.

This is the first version. It is tested on a simulated board, not yet on a real one.

## Start it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), or its ASP.NET Core runtime for the packaged version, and a board with firmware 3.10.0 or newer, an SD card (FAT32) and a WiFi connection.

```sh
dotnet run --project src/Daqifi.Monitor -- --demo   # a look at it, with a simulated board
dotnet run --project src/Daqifi.Monitor             # with your board
```

Open <http://localhost:8787>, choose "Find boards" and connect. Recordings and settings are in the folder `DAQiFi Monitor` in your home folder.

On a Mac, `start.command` of the packaged version starts it and keeps the Mac awake.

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

## Without a computer beside the board

This is a draft and needs firmware that does not exist as a release yet. The board connects to a server by itself, and the monitor runs on that server.

1. On the server, run the monitor once with `--door-setup`. It shows a command. Send it to the board over USB.
2. Start the monitor with `--door 8901`.
3. Put a proxy with HTTPS in front of that port, for the path `/link/board` only. The WiFi module of the board knows only older ciphers, so the proxy needs a certificate with an RSA key and `DHE-RSA-AES128-GCM-SHA256`. With nginx:

```nginx
ssl_protocols TLSv1.2 TLSv1.3;
ssl_ciphers ECDHE+AESGCM:DHE-RSA-AES128-GCM-SHA256;
ssl_dhparam /etc/nginx/dhparam.pem;

location = /link/board {
    proxy_pass http://127.0.0.1:8901;
    proxy_http_version 1.1;
    proxy_set_header Host $host;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection upgrade;
    proxy_read_timeout 10m;
}
```

4. On the page, search for boards and choose "The board that calls in". The page has no password, so open it over Tailscale.

## What to expect

- The board can't record and send a file at the same time. A collection stops the recording, copies the file and starts the next one. The page says how long the pause will be.
- During a recording you see the state of the board, but not its readings. They come with the next collection.
- Without a network the board goes on recording. The monitor collects the file when the board is back.
- After a restart of the board or of the computer, the monitor starts the recording again.
- A file counts as collected only if the board sent all of it. Nothing on the SD card is deleted or written over.
- The monitor fetches its own files by name. It reads the list of the card only when you ask: with many files, that list can come cut off over WiFi, and a board has stopped answering after one.
- The monitor leaves the board alone while another program streams from it.

## Work on it

Read [AGENTS.md](AGENTS.md) first. [model/slices](model/slices/) has the rules of each step, and [model.svg](model/model.svg) shows how they fit together.

```sh
dotnet test
```

No test needs a board. `src/Daqifi.Monitor/Simulation/SimulatedBoard.cs` follows the rules of firmware 3.10.0. `MonitorEngine` decides what happens and when, `Boards/Board.cs` has the commands of the board, and `Recordings/RecordingLibrary.cs` keeps the files. Files are read and exported with [Daqifi.Core](https://github.com/daqifi/daqifi-core).
