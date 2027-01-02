# What we know, and from where

**Recording and copying have run with real boards on a Mac, from December 29 to 31, 2026. The web version has run only with the simulated board.** Each paragraph below says which version and which kind of board.

## The monitor, with the simulated board only

- On 2026-12-28, all tests passed on Linux. They run whole visits against a simulated board on a TCP port.
- The page was opened in Chromium, at the size of a phone and of a computer.
- Three files that two real boards recorded were read, charted and exported. The simulated board served them. They are not in this repository, because they contain a serial number.

## Card failures, USB and recordings without the card

On 2026-12-29, only on Linux and with the simulated board:

- The simulated board lost its card, failed single writes, took no data without a word, had no card and lost its power. The monitor found each case and marked the recordings.
- The monitor recorded over a serial port (a Linux pseudo terminal), to the card and straight to the computer at 1,000 Hz.
- The clock check was run on seven files that two real boards recorded at 100 and 1,000 Hz. No step between two samples differed from the rate, so good data raises no false alarm there.

Not checked: a card that fails on a real board, Windows and a real webhook.

Version 0.2.1 adds an installer for the Mac. On 2026-12-29 it ran on Linux with stand-ins for `launchctl`, `caffeinate` and `xattr`: install, update and uninstall worked, also with a space and an `&` in the path. That version did not run on a Mac. On 2026-12-30, the installer put 0.2.3.1 and then 0.2.3.2 on a Mac, the second one as an update.

From a test on two real boards, without the monitor (2026-12-29, firmware 3.10.0, 3 inputs, 100 Hz, 75 s): with the WiFi module off, 4 of 4 recordings were clean. With it on, 4 of 4 had 12 to 15 errors. The numbers are small. It matches firmware issue 1657.

More runs that night: with the module off, 8 of 8 clean. With it on and the board set to join a network, 29 of 29 had errors or did not start. It also fails when the board finds no network. With it on and the board as its own access point, 4 of 4 were clean. The module is on again 2.5 seconds after a restart (3 of 3).

Version 0.2.0 ran on a real board over USB the same night. Six of six files from the card and two of two that came straight to the Mac are complete. Version 0.2.2 waits after it switches the module off, and keeps it off for copies. On the same board, three starts in a row worked, and the module was on again after each stop. Two recordings at 1,000 Hz straight to the Mac are complete. So is one whose monitor was killed and started again 45 seconds later.

Over WiFi only, the board refused the first start on its card, and 0.2.2 recorded nothing. Version 0.2.3 tries again and then records straight to the computer. The next paragraphs have the results on a real board.

Version 0.2.3 ran on that board over USB on 2026-12-29. The board was restarted five times during a recording. Each time the monitor went on by itself within about a minute and marked the gap. After three restarts without a recording, all files were complete. The WiFi module was off in all nine recordings. The long run after it took 14 hours and 32 minutes, with a new file each hour: 15 of 15 files are complete, with 521,434 samples. About 13 seconds are missing at each change of file.

Over WiFi only, 0.2.3 started five of five recordings on the card, and all five lost data. It warned in four of them and stayed on the card. One recording straight to the computer, 2 minutes at 10 Hz, was complete. Some small files had no mark until the rest of their recording arrived. Then all five were marked with gaps, 9 to 56% of their samples. Two files that the board refused over WiFi came over USB later. Two of six stops got no answer within 100 seconds. Version 0.2.4 moves to the computer after the first loss, marks each file and answers a stop before the copy. That ran only with the simulated board.

After a restart of the board, 0.2.2 copied the file that was cut, marked its missing end and recorded again after 9 seconds. The recording had been stopped before the restart, so this was no loss of power. Right after a restart, the board can refuse to switch its WiFi module off (-200). Version 0.2.3 then tries again, and does not record to the card while the module is on.

On 2026-12-30, a real loss of power for one minute did not end well with 0.2.3. The board came back in standby and refused its WiFi module, its card and three starts. The monitor recorded straight to the computer after that, and a little over 4 minutes are missing. Version 0.2.3.1 switches the board on first. On the same board it recorded on the card again 13 and 17 seconds after two such cuts. But the two cut files stayed on the card without a message, because the note of the board beside them was empty. Version 0.2.3.2 asks for these files by name. It passed two more such cuts on that board: new recordings began 37 and 16 seconds after the power came back, and both cut files came by themselves, marked with gaps. The note of the board had 0 bytes for each recording that a loss of power ended. An update of the monitor during a recording passed too.

## Shared recordings

On 2026-12-29, in Chromium on one computer: a link opened a recording for a visitor without a password, and ended when the owner ended it. A saved page opened from the disk without a server. No link has been used on a public server, and no file went anywhere.

## The web version, on one computer only

- On 2026-12-28, a monitor with the simulated board sent its state and a recording to a web version on the same computer. The file arrived without a difference.
- Tests cover the login, a wrong key, damaged files, a server that was off, and the alerts.
- It has not run on a public server, behind a proxy or with a real webhook.

## From the firmware source, version 3.10.0

- During a recording to the card, the board answers only questions about its state. It refuses the list of files, the free space and a download.
- A download with a tag tells its length first and `OK` with the same number at its end. Files of 1,000,000,000 bytes or more can't be sent this way.
- A folder holds up to 64 files. The next ones go to `P001`, and so on to `P064`. The board refuses a start when all are full.
- The board serves one TCP client. It closes a second one and keeps the first.

On 2026-12-30, 0.2.4 ran on a board with an early build of firmware 3.10.0, which refuses to tell its state during a recording. So this was no test of the recording. It showed three faults: the page said that the board had sent nothing, the list said "Recording stopped." while the board still recorded, and the monitor opened the USB port of another board to search. Version 0.2.5 corrects them.

The same day, 0.2.5 ran over USB on a board without a card. The board refused the start three times in 10 seconds, and the monitor recorded straight to the computer. After one minute without power it went on by itself. The cut file is marked with gaps, and the next one is complete. A stop was answered within about 1 second. A recording on the card with 0.2.5 has not run on a board with the published firmware yet.

Version 0.2.6 gives each file a name that is not in use, also when the clock goes back, and corrects two faults in the transfer to the web version.

On 2026-12-30, 0.2.6 ran over WiFi on a board with the early build of 3.10.0 that refuses its state. This test did not pass. After a minute the page said that the board was offline, and a stop never reached it. A recording on the card had 56 write errors, and one of its files could not be read. The monitor marked it with gaps. After three refused starts of the card, the samples came straight over WiFi, and both of those files arrived. The same day, 0.2.8 ran on that board. It answered 10 stops within 2 seconds and never called the board offline while it recorded to its card. One of these stops came during a recording to the card, and the board had really stopped. The others came after a card fault, while the samples came straight over WiFi. The card failed after 41 to 85 seconds in each run, so a look during a longer recording to the card is still open. With 0.2.7, the page once showed the rest of a stream as an error. Version 0.2.11 reads past it. That ran only with the simulated board.

The same day, 0.2.9 ran over USB on a third board with the published firmware 3.10.0, and passed. A short run with 0.2.10 passed too, with more than 2 minutes on the card.

Since version 0.2.15, the monitor stops a stream only with a proof that it is its own. On 2026-12-30, 0.2.13 recorded straight to the computer over USB on a board with the published 3.10.0. The monitor was killed after 28 seconds and started again after 2 minutes. It ended its own stream and recorded on by itself in a new file. The cut file is marked with gaps, and a stop was answered at once.

On 2026-12-31, 0.2.15 ran on two boards with firmware 3.10.0 and a Mac:

- During a recording to the card, the board told its largest file size and its rate. In a stream that began after it over USB, the counters of the card were zero. After a start that the board refuses, it still tells the rate, so the rate does not show that a stream runs. The monitor asks for that first.
- After 7, 17 and 37 write errors, the board had counted 11,789 to 11,798 samples in 118 seconds at 100 Hz. So the counters go on through a failure of the card. They were read after the stop only.
- The monitor was killed during a recording to the card and started again after 2 minutes and 25 seconds. It knew its recording, and both files are complete.
- It left the stream of another program alone. "Stop it anyway" ended that stream after a question.
- Over WiFi, 22 minutes: it noticed the failed card after 40 seconds and recorded straight to the computer. The five files are complete, with 4 to 6 seconds between two files.

The same tests showed three faults. The monitor asked a newly chosen board for the files of the earlier one and then forgot them. Over WiFi, one unreadable file held back the others of its recording. And after a stream of another program, it took the counters of that stream for its own file. Version 0.2.16 corrects them.

Also on 2026-12-31, 0.2.16 with Daqifi.Core 2.7.0 ran on two boards with firmware 3.10.0:

- One board lost its power after a recording, and the other one was chosen. The page said that a recording waits on the card of the earlier board. The file arrived 18 seconds after that board was chosen again.
- A recording of 3 minutes to the card, copied over USB, is complete.
- Over WiFi, two recordings of 3 minutes did not stay on the card. The board refused the first one three times, and the second one lost samples after 49 seconds. Both went on straight to the computer, and those parts are complete. The part on the card is marked with gaps. One of its files came only over USB. The known fault of firmware 3.10.0 with WiFi (firmware issue 1657) prevents a clean recording to the card there.

Then 0.2.17 ran on one of these boards over USB:

- A recording of 3 minutes to the card is complete.
- The monitor was stopped during a recording. Another program ended that recording, switched the card off and streamed over USB for 20 seconds. After its next start, the monitor copied its file and said that the board had stopped by itself. It gave no number of missing samples and did not blame the card. The next recording ran on the card and is complete.
- With a settings file written by hand, without the serial number of the board, the monitor took none of its recordings for its own. The page always saves that number. Version 0.2.18 takes it from the board if it is missing, tested with the simulated board only.

One unreadable file of a recording was tested with the simulated board only.

A board with firmware 3.10.0 split a recording into two files, over USB, 4 inputs at 1,000 samples a second and a limit of 200,001 bytes. The first file ended after a whole sample, 251 bytes over the limit. The second one began with a message about the board, and its first sample came one interval after the last one of the first file. The simulated board now splits in the same way. This was one split, checked without the monitor.

## The packages, on machines of GitHub

Each change of the program or its packages runs this with the simulated board: install the package, record with the installed program, install a newer version during the recording, collect the file and remove the program. The recording has to be there at the end. On 2026-12-31 it passed on Windows Server 2025 and on Ubuntu 24.04 for x64 and Arm.

Until version 0.4.0, the monitor could not prove on Windows that a recording was its own after an update, and asked the owner. Windows listed the request to stay awake during the recording.

That test found a start that took more than 90 seconds. A service starts in the folder `/`, and .NET put a watch on every folder of the disk. The monitor now starts in less than a second there.

On 2027-01-01, the package for Linux of version 0.5.0 (built from commit c54d795) went through the steps of the guides, on Ubuntu 24.04 with systemd in a container and with the simulated board:

- It was installed over the published 0.4.0 during a recording to the card. The same recording went on, and its file was complete.
- MQTT was set up with TLS, a password and a certificate from a private authority that this computer trusted, InfluxDB with a token, and OPC UA and the page for Prometheus were turned on. All four worked at once from the installed service.
- After a recording to the card and two to the computer, InfluxDB had all 163,614 samples.
- After a restart of the container all connections were back. After the package was removed and installed again, the recordings and the settings were still there.

Not checked: a real board on Windows, on Linux or on a Raspberry Pi, a computer with a screen that goes to sleep, and the warnings of Windows and macOS for a program without a signature.

## Several boards

On 2026-12-31, only with simulated boards: two boards recorded side by side, one went silent and the other was collected as before, and a stop reached only the board that it named. A removed board had its recordings again after it was added again. The web version kept both apart.

On 2026-12-31, a build of version 0.4.0 ran for 20 minutes with two real boards over USB on a Mac with an Apple chip, beside another monitor that recorded a third board. Both boards recorded for 16.5 minutes, 3 files each. Six files were downloaded, and the other board recorded during each. After the program was killed and started again, both recordings went on without a question. A stop reached only the board that it named. A removed board had its four recordings again after it was added again. The monitor called every checked file complete. The samples in them were not compared with anything else. The published 0.4.0 has other words for a lost board than that build.

Not checked: two real boards on Windows, on Linux or over WiFi, a real search while another board records over USB, and more than two boards for one monitor.

## From tests that others ran

- The firmware bench copied 32 of 32 files over WiFi without a wrong byte, at about 290 KB per second (firmware issue 1260).
- A board with firmware 3.9.1 cut a long list of files over WiFi and then stopped answering (daqifi-app issue 857).
- WiFi can stall during a recording to the card (firmware issues 881 and 1234).

## A recording after a restart of the computer

On 2027-01-01, from the source of firmware 3.10.0 and with the simulated board only:

- The board tells the count of its own 42 MHz counter at the last sample, the counts between two samples and how many samples were due. No stream resets that counter, so these numbers show where a stream began (INV-123).
- If the owner chose it, the monitor knew its recording by them and the clock after a restart of the computer. Without that choice it asked the owner. It used the clock only while the system said that it follows a time server. Until then it asked the owner, and after that it went on. It left alone a recording that another program had started meanwhile, also exactly one turn of the counter later, and with a clock that was wrong by just that time.
- A virtual computer with Ubuntu 24.04 really restarted during a recording. The simulated board ran outside it. The new version went on after the restart, and the version before it asked the owner. When another program replaced the recording during the restart, the new version left it alone.
- By the source, the event register of the board misses a start over a running stream. The monitor does not use it.

The same day, a script asked the same questions of a real board over USB (firmware 3.10.0, 3 inputs, recording to its card, 30 looks in about two minutes). The monitor itself did not run.

- At 10 Hz every look fit exactly. At 1,000 Hz the count was off by 0.3 microseconds at most.
- At 1,000 Hz, up to 120 samples passed during one look. The first version of the rule allowed 0.2 ms, and so only 255 samples for two looks. It now allows 0.02 ms, and 2 seconds for both looks, which is 2,000 samples here.
- While it recorded to its card, the board refused a new file name, another target and a second start. The first recording went on.

Over WiFi, a second real board answered the same questions (30 looks at each rate):

- At 10 and 1,000 Hz the count was off by 0.8 microseconds at most, and every look fit.
- At 1,000 Hz most looks took 50 to 70 ms, but 4 of 29 took 0.6 to 1.2 seconds. In the longest one 1,196 samples passed. So the monitor now asks again when more than half a second passed. That part ran only with the simulated board.
- Both recordings lost data on the card while WiFi was on, as described above.

Not checked: a restart of a computer with a real board. When the numbers don't fit, the monitor asks the owner as before.

## Values for Prometheus and Grafana

On 2027-01-01, on Linux, with the simulated board and the real programs in containers (Prometheus 3.17.0, Grafana 13.4.1):

- `promtool` accepted the format and the example configuration. Prometheus read the monitor every 15 seconds with the token.
- The dashboard showed the state, the battery and the voltages of a recording that came straight to the computer. Its rate was 10 samples per second, as chosen.
- After a change to a recording on the card, the voltages were gone and the state stayed.

From the firmware source, version 3.10.0: the board answers only some questions during a stream. They carry `SCPI_TAG_STREAM_OK` in `SCPIInterface.c`, and `MEASure:VOLTage:DC?` does not. So there is no voltage during a recording to the card.

Not checked: Prometheus on another computer, and the firewall of Windows.

## Samples in InfluxDB

On 2027-01-01, on Linux, with the simulated board and the real programs in containers (InfluxDB 2, Grafana 13.4.1):

- The setup refused a wrong token and kept nothing. InfluxDB answered 401, 403 or 404 to a wrong token, a token without the right to write, and a bucket that does not exist. The setup left no point in the bucket.
- Two files from the card with 36,000 samples each and a recording to the computer came into the bucket: 74,004 points for each analog input. After the list of sent files was deleted, the monitor sent them again, and the number stayed the same.
- InfluxDB answered 422 to samples older than the bucket keeps them, and took the others of the same request.
- The dashboard showed the voltages and digital inputs of these files.

Not checked: InfluxDB Cloud and InfluxDB 3.

## MQTT and Home Assistant

On 2027-01-01, on Linux, with the simulated board and the real programs in containers (Mosquitto 2, Home Assistant 2026.12.4):

- The setup refused a wrong password and kept nothing.
- Home Assistant showed the board without any configuration. With a recording to the computer, its voltages and digital inputs appeared. With one to the card, they were not available.
- After a recording with another input, Home Assistant had that one and not the ones from before.
- Mosquitto was started again without what it had kept. Within 25 seconds all values were back.
- The monitor was killed. Three seconds later all values were unavailable. After its next start they were back.
- After an empty address and a restart of the monitor, Home Assistant had no board of it any more, and the broker had no message.

- Mosquitto with TLS, a password and a certificate from a private authority: the setup refused the broker until this computer trusted that authority, and named the certificate as the reason. After that it refused a wrong password and accepted the right one. An earlier build refused the trusted certificate too, because nobody could tell whether it was revoked. With a list of revoked certificates on a web server, Mosquitto was refused with a revoked certificate and accepted with a good one. When that server never answered, the setup took 15 seconds and accepted the broker.

On 2027-01-01, on a Mac, with one real board on firmware 3.10.0 over USB, the package of commit fe332a0 and a small broker without a password or TLS: live values arrived every 10 seconds, and a switched input followed within 2 seconds. There were no values after the recording or during one to the card. The monitor was back 10 seconds after the broker was started again. When the monitor was killed, the broker said offline within the same second.

Not checked: a real board with Mosquitto or Home Assistant, and a loss of power of the computer.

## OPC UA

On 2027-01-01, on Linux, with the simulated board and real programs (Ignition 8.3.11 and Telegraf 1.41.0 in containers, and the Python client asyncua):

- Ignition found the server, showed its certificate and connected with the name and the password. It showed the voltages of two inputs, the battery and the recording as good. An input that was not recorded was out of service.
- Ignition connected again by itself after a restart of the monitor. That took about a minute, because Linux kept the port for that long.
- Telegraf read the state, the battery and a voltage every 2 seconds.
- The Python client found all values and subscribed to them. The server refused it without encryption, without a name, with another name and with a wrong password. It also refused to write a value or a name, and to add or delete a node.
- The server worked at `localhost`, at the name of the computer and at its address.

Not checked: a program on another real computer, the firewall of Windows, and the control systems of other makers.

## Other programs, with a real board

On 2027-01-01, on a Mac, with one real board on firmware 3.10.0 and a build of this version before its last corrections. A small program took the place of InfluxDB, and the Python client asyncua read OPC UA. MQTT was not part of it.

- During a recording to the computer, the page for Prometheus counted the samples on. OPC UA showed the recorded inputs as good and the others as out of service. When a digital output with a wire to an input was switched, the live values followed within about a second.
- During a recording to the card, neither had a voltage.
- Every sample in the files was in the database with the same time and values: 30,137 from a recording to the computer, 73,436 from three files of the card, and 44,289 from a recording over USB at 1,000 samples a second.
- The same wire shows how good the times are. At 1,000 samples a second over USB, a switch was in the file 5 to 12 ms after the command. At 100 a second it was 12 to 30 ms.
- Over WiFi at 100 samples a second, the monitor was killed during a recording to the computer and started again. The board still sent its samples, and the first look could not read its state. The second one could, and the next file began 65 seconds after the kill.
- The same at 1,000 samples a second with 8 inputs, with a build that ends such a stream before its first question: no look could read the board, three times. The reason is in the bytes that the board sent then. At this rate, samples came between the pieces of all 10 answers, and at 100 a second in 1 of 5. Firmware 3.10.0 ends a WiFi stream by itself 60 seconds after its client left, and then the monitor went on. Since then the monitor takes the samples out first. It reads all 15 answers from the recorded bytes, and the simulated board mixes them in the same way. Tried with the real board after that, three times at 1,000 samples a second and once at 100: the next file began one second after the start of the monitor. The stream of another program at the same rate was left alone and went on.
- Over WiFi at 1,000 samples a second, the first test had the switch 8 ms before the command, and 12.5 ms before it 18 seconds later. Nobody knows why. In a second test of 10 minutes it was 14 ms after the command at the start and 11 ms after it at the end, as two ordinary clocks differ.

## All connections at once, for hours

On 2027-01-01, on Linux, with three simulated boards and the real programs in containers (Mosquitto 2.1.4 with TLS and a password, InfluxDB 2.10.3, Home Assistant 2026.12.4, Prometheus 3.17.0, Grafana 13.4.1 and the Python client asyncua for OPC UA). One board recorded to its card, one straight to the computer, and one changed between both. For 5 hours and 17 minutes, a program disturbed them 137 times, one after the other: it stopped or froze the broker and InfluxDB, started Home Assistant and Prometheus again, cut connections, took boards off the network, and killed the monitor 12 times. The build changed three times during the run. The last 1 hour and 50 minutes ran with commit 45ea896, after an update during the recordings.

- All 23,036,270 samples of the files were in InfluxDB, with the same time and volts. Between the first and the last time of each file, there were no others.
- 70 seconds after each disturbance, Prometheus, the OPC UA client and the broker had new values again, and Home Assistant showed the boards.
- The monitor used 191 to 263 MB of memory and 251 to 276 open files, with no growth over the hours.
- Once, the monitor could not prove after a break that a recording was its own, and asked the owner. That is the rule, and a person had to answer.
- When a connection broke during a recording straight to the computer, the next file began at the next look, up to a minute later (INV-076). In most cycles it was about 55 seconds. Since version 0.6.0 the monitor tries again after 2 seconds (INV-155). With a real board the pause was 1 to 43 seconds, by the kind of break (see [A full disk and broken connections](#a-full-disk-and-broken-connections-with-a-real-board)).
- This run did not find that some choices of inputs went to InfluxDB under a wrong name, for example AI1 and AI2 both as AI2 (INV-170). Its inputs were AI0 and AI1, AI0 and AI3, and AI2 alone, and none of them shows it. A real board has passed since then with AI1 and AI2, with AI1 and AI3, and with AI0, AI1, AI3 and AI5.

Not checked: real boards for hours, and a run of days.

## Sensors with names and units

The tests compare each kind with values calculated by hand: two points, 4 to 20 mA, and a thermistor to GND and to the supply, with and without the 20 kΩ of a Nyquist 1 input. They also read the names, units and values from the table, the chart and each of the four connections to other programs.

- The 20 kΩ come from the schematic of the Nyquist 1. A measurement at one input of one board gave about 19.4 kΩ. Known resistors in both thermistor circuits and a known current were not compared with a board yet.
- On 2027-01-01, on a Mac, a real board on firmware 3.10.0 had a wire from a digital output to AI0, set up with two points. In all 3,458 rows of the table, the value fit the volts. AI1 was open and set up as a thermistor: it gave about -60 °C, and never an empty value. A change during a recording to the card counted from the next file.
- No thermistor and no transmitter was connected to a board yet.
- With the demo board, both dashboards showed two sensors in Grafana 13.4.1, from Prometheus 3.17.0 and InfluxDB 2.

## Alarms on values

On 2027-01-01, on a Mac, with a real board on firmware 3.10.0 and commit 0f0f29a9. An output of the board was wired to its input AI0, with a limit of 50 % for 5 seconds. The messages went to a small receiver on the same computer.

- Over USB, straight to the computer: 3 seconds above the limit gave no message. Later the value went above the limit and stayed there, and the message came about 6 seconds after the switch. One more came 15 minutes after the first, and none after the confirmation. When the value was low again, the message "well again" came 61 seconds later. The file has 113,066 rows at 100 Hz, without a gap.
- Over WiFi, with a connection cut for two minutes while the alarm was open: one alarm in the list, not two. A second one later had its own entry.
- Not tested: an alarm from a file of the card on a real board. Over WiFi, the board refused 12 of 13 starts on its card while its WiFi module had power, also after a restart of the board. With the module off, on USB, it refused 1 of 5. Its own log said "[SD] Mount failed after 10 attempts" each time. The monitor listed it, sent a message and went on without the card. This is one board, and its card had faults before, so it does not show what other boards do.
- In two runs over WiFi the recording was stopped less than a minute after the value was low again. The list then had the time of the next look as the end, 54 and 53 seconds after the stop. Now it has the time of the last sample (INV-163). With that correction (commit 67a4f86c) and the same stop over USB, the end in the list was 1 second before the stop, twice, and no further message came.

No message went to a real phone, and no real sensor was connected.

## Reports

Only with the simulated board so far. The tests read the words and numbers from the finished PDF and compare them with what the simulated board measured: a peak of one sample, a time that cuts through two files, lost samples, a changed file, an unreadable file, and a sensor that changed between two files.

A report of 3.6 million samples, an hour of three inputs at 1,000 Hz, took 6 to 7 seconds on a computer in the cloud. It was not measured on a Raspberry Pi.

Not checked: a recording of a real board, and a printed report.

## A full disk and broken connections, with a real board

On 2027-01-01, on a Mac, with a real board on firmware 3.10.0 and builds of version 0.6.0.

- Time without a recording after a break, straight to the computer: 0.9 and 1.5 seconds after the WiFi connection was cut, 31 seconds after it went silent, 5 seconds after the USB port was off for 3 seconds, and 43 seconds after it was off for 40. Each time the next file began by itself, and the first one was marked with its gap.
- With a full disk during a recording to the card, the stop reached the board, and the file came when there was room.
- With a full disk during a recording straight to the computer, a stop 8 seconds later did not reach the board, twice. The page said that the recording had stopped, and the board streamed until there was room again. Now the monitor asks the board first (INV-032, INV-154). With that correction (commit 20093914), the board had stopped at once after the same stop, over USB and over WiFi, while the disk was still full.
- Without a stop, the recording went on in a new file 14 seconds after the disk had room again.
- With a disk that was read-only for 12 minutes, a recording of 8 inputs at 1,000 Hz went on on the card. Its file came 67 seconds after the disk took files again, with all 727,964 rows.
- The last sample in the file was 1 to 5 seconds older than the moment when the disk was full. Probably the later ones were still in memory.

## A year of use

On 2027-01-01, on Linux, with the simulated board and made-up files: 8,760 recordings of an hour each, with 3 inputs at 10 Hz. That is 4.7 GB for a year of one board. The small computer is a container with 15 % of one processor and 350 MB of memory. No real Raspberry Pi was tried.

| | This computer, 4 processors | The small computer |
| --- | --- | --- |
| Start of the program | 0.8 s | 9 s |
| First list after a start | 1.4 s | 23 s, or 32 s with four such boards |
| Later questions of the page, every 5 seconds | 0.06 s | 0.3 to 0.5 s |
| Chart of an hour | 0.3 s | 0.2 to 2.7 s |
| Table of an hour | 0.4 s | 2 to 3 s |
| Memory | 250 MB | 190 MB, or 300 MB with four such boards |

An hour of 8 inputs at 1,000 Hz took 40 s for its chart and 66 s for its table of 529 MB on the small computer, with 138 MB of memory.

Corrected after this measurement:

- "Show all" held the page for 4.3 seconds, and on a browser slowed down six times for more than 30. Now it is 1.2 and 9 seconds.
- The dates had no year, so a recording of last January looked like one of this January (INV-181).
- The first sending of a year to InfluxDB wrote 4.8 GB to the disk, because the whole list of sent files was written after each file. Now it is 1.2 MB, and the sending of 8,760 short files took 10 seconds in place of 33.
- A chart that was not open before could not be opened while the disk was full (INV-180).

While the monitor ran, 50 of 200 recordings were deleted and 50 were moved away and back. The page followed each time, InfluxDB got the others, and nothing failed. With a board that is off, the log grows by one line a minute, about 38 MB in a year.

### Recordings by month

The same year of files, later on 2027-01-01. The page replaces "Show all" with a line for each month (INV-186, INV-183).

- A month with 744 recordings opened in 0.05 seconds.
- The ZIP of a month had 744 recordings with 400 MB, all of them byte for byte as in the folder. It had 325 MB and took 5 seconds, or 36 on the small computer, with 174 MB of memory.
- With one file cut short, the download broke off, and no program opened what had arrived.
- The tests put the files of a ZIP into an empty folder, and a new library showed the recordings with their checks and charts.

## The times in a table, in another time zone

On 2027-01-01, on Linux with made-up recordings, a table got its offset from UTC from the computer that made it. With the computer set to Berlin, a table of a recording from Denver had `+01:00` in place of `-07:00`, so its times were 8 hours wrong. That also concerned a web version on a server in another zone. On the same computer, a file that began in the first of the two equal hours of autumn was one hour off. Now the offset comes from the recording (INV-027). Charts, InfluxDB and the original files were right before.

## The first hour with the published 0.6.0

On 2027-01-02, the published package for Debian and Ubuntu was installed in a Linux container and used with the simulated board, by its guide only. A first recording was collected, checked and opened as a chart and as a table. An installation of 0.4.0 was updated during a recording to the card. The recording went on, and the next file was complete. No installer for Windows or Mac and no real board was used in this walk.

Corrected after it, in the source and not in 0.6.0:

- The page without a board showed an empty list of recordings before the way to connect one (INV-187).
- A page that was open during the update kept the old version without a word (INV-188).
- A second monitor on a used port ended with an error over many lines (INV-189). After the correction, a restart right after 20 closed connections still got its port.
- The guide asked for the .NET SDK to try the program without a board. The installed program has the demo, now on a port of its own.

## The inputs before a recording

On 2027-01-02, "Check the inputs" ran on a real Nyquist 1 with firmware 3.10.0, over USB and WiFi (INV-190 to INV-193).

- The first values came after 0.24 s over USB and 0.39 s over WiFi, and then once a second. From standby over USB they took 6 to 7 s and were right at once. A board in standby can't be reached over WiFi.
- An input that was wired to an output followed it with the next reading.
- Afterwards the power, the inputs and the remembered sampling rate were as before. The rate was not lowered in this test.
- A recording to the card, a closed page, a stream of another program and the end after 5 minutes each ended the check as described.
- In standby the board gave 9.91E+37 for inputs that are on, and 0 for the others.
- Fault: after another program had switched inputs off during the check, the page showed 0 V for them. Now it shows "no value". That was tested with the simulated board only.

Not tried: the start of a recording over WiFi during a check, and a stream of another program over USB while the monitor uses WiFi.

## Boards that are not a Nyquist 1

Simulated boards only, no real one, 2027-01-02: 3 inputs of ±2.5 V, 4 of ±50 mV, 8 of ±10 V (as the Nyquist 3 will describe itself), 24 of 0 to 50 V and 32 of ±10 V, with converters of 16, 18 and 23 bits for the whole range. Recordings to the card and straight to the computer, the check of the inputs, CSV and the report had the right voltage on each input. Four places did not work with more than 16 inputs and are corrected.

A real Nyquist 3 with firmware 3.10.0 and older describes half of its range, so the monitor would show half of the voltage. The correction belongs in the firmware.

## Not known yet

- How long a real collection pauses a recording.
- Whether a board stays reachable for a week.
- Whether the search for boards works on a Mac that has not allowed the local network.
