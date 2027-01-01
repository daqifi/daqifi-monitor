# Show your boards in other programs

The monitor can give the state of your boards and their values to other programs. This is off until you turn it on. No program can change anything through it.

| You want | Use |
| --- | --- |
| See how your boards are now, and get an alert | [Prometheus](#grafana-and-prometheus) |
| See your boards in Home Assistant, Node-RED or another program with MQTT | [MQTT](#home-assistant-and-mqtt) |
| Read your boards in the control system or the historian of a factory | [OPC UA](#opc-ua) |
| Keep every sample in a database and draw it, also from the SD card | [InfluxDB](#influxdb) |

You can use all of them at once.

## Which values come when

It depends on where you record to:

| Record to | State of the board | Voltages |
| --- | --- | --- |
| The SD card of the board | Live, at most a minute old | With each collected file, at the earliest every 5 minutes. The board refuses to give a voltage while it records to its card. |
| This computer, without the card | Live, at most a minute old | Live |

A recording without the card stops when the connection does. So use the card for data that you can't lose, and this computer when you want to see the values at once.

If you [give an input a name and a unit](sensors.md), every program gets its value in that unit too, beside the volts.

## Grafana and Prometheus

[Prometheus](https://prometheus.io) asks the monitor for values every few seconds and keeps them. [Grafana](https://grafana.com/grafana/) draws them.

![The dashboard in Grafana: the state of a board over time, and the voltages of three inputs](../.github/images/grafana.webp)

Prometheus keeps only what it reads at that moment. So it gets the voltages of a recording to this computer, but not those of a file that comes later from the SD card. At 15 seconds between two readings, it does not get each sample either. For all samples, use [InfluxDB](#influxdb).

1. On the computer of the monitor, open <http://localhost:8787>, open "Values for Grafana and Prometheus" and choose "Turn on". The page shows a token once. Copy it.
2. Save the token in a file with the name `daqifi-token`, beside the `prometheus.yml` of your Prometheus. The file must have nothing else in it.
3. Add the job from [this example](../integrations/prometheus/prometheus.yml) to your `prometheus.yml`, and restart Prometheus.
4. In Grafana, choose "New", then "Import", and give it [this dashboard](../integrations/prometheus/grafana-dashboard.json).

If Prometheus runs on another computer, also choose "Other computers can reach it", and put the name or address of the computer of the monitor in place of `localhost`. Its firewall has to let port 8789 through. The token and the values cross your network without encryption, so do this only in a network that you trust.

If Prometheus runs in Docker on the computer of the monitor, start its container with `--network host` (Linux). On a Mac or on Windows, use `host.docker.internal:8789` as the address.

### The values

Each value has the number of the board in `id` and its name in `board`. A value is missing while the monitor does not know it, for example the battery of a board that is out of reach.

| Name | What it is |
| --- | --- |
| `daqifi_board_online` | 1 if the monitor reached the board at its last look |
| `daqifi_board_last_contact_timestamp_seconds` | When it last did |
| `daqifi_board_battery_ratio` | The charge of the battery, 0 to 1 |
| `daqifi_recording_wanted` | 1 from your start of a recording until your stop |
| `daqifi_recording_running` | 1 if that recording runs. Missing while the board is out of reach, because it can still record. |
| `daqifi_recording_straight_to_computer` | 1 if the samples come straight to the computer |
| `daqifi_recording_samples_total` | Samples in the current file. It begins again with each file. |
| `daqifi_recording_lost_samples_total`, `daqifi_recording_lost_bytes_total` | What is lost in the current file. Only for a recording to the card. |
| `daqifi_sd_card_trouble` | 1 after the card failed, until it has proved that it works again |
| `daqifi_sd_card_free_bytes`, `daqifi_sd_card_size_bytes` | As they were after the last collection |
| `daqifi_last_collection_timestamp_seconds`, `daqifi_next_collection_timestamp_seconds` | When files came and will come |
| `daqifi_recordings` | The recordings on the computer, with `state` as `complete`, `gaps` or `unknown` |
| `daqifi_input_volts` | The last voltage of each analog input, with `input` as `AI0`. Live recordings only. |
| `daqifi_sensor_value` | The last value of each [sensor](sensors.md), with `input`, `sensor` and `unit`. Live recordings only. |
| `daqifi_digital_input` | 0 or 1 for each digital input, with `input` as `DIO0`. Live recordings only. |

To get an alert from Grafana when a board should record and does not, use this rule: `daqifi_recording_wanted == 1 unless daqifi_recording_running == 1`. The monitor can also [send you a message](getting-started.md#5-get-a-message-when-something-is-wrong) by itself.

## InfluxDB

[InfluxDB](https://www.influxdata.com) is a database for values over time. The monitor sends every sample of a recording there after its file is on your computer and checked. So a recording to the SD card arrives as often as you collect it, at the earliest every 5 minutes, and a recording to this computer arrives after its end. Each sample has the time at which the board measured it. A break of the network loses nothing: the monitor tries again every minute.

You need the address of InfluxDB, an organization, a bucket, and an API token that may write to this bucket. The token needs no other right.

1. On the computer of the monitor, run the [command for your computer](getting-started.md#5-get-a-message-when-something-is-wrong), but with `--influx` in place of `--alerts`.
2. Answer its questions. It asks InfluxDB at once whether the token works, and keeps nothing if it does not. It also asks whether to send the recordings that are on the computer already.
3. In Grafana, add InfluxDB as a data source, with the query language Flux and a token that may read the bucket. Then choose "New", "Import", and give it [this dashboard](../integrations/influxdb/grafana-dashboard.json).

![The dashboard in Grafana: the voltages of three inputs from two files of the SD card](../.github/images/influxdb.webp)

The page of the monitor shows how many files it still has to send, and names a file that InfluxDB refuses. InfluxDB refuses, for example, samples that are older than the bucket keeps them.

To stop, run the command again and leave the address empty. What is in the database stays there. If you choose another address or bucket, the monitor sends the recordings there from the beginning, or only new ones, as you answer.

### The points

| Part | Value |
| --- | --- |
| Measurement | `daqifi` |
| Tags | `board`, the name of the board, and `id`, its number in this monitor |
| Fields | `AI0` and so on in volts, `DIO0` and so on as true or false, and for each [sensor](sensors.md) its name and unit, for example `Oven 2 (°C)` |
| Time | In nanoseconds, in UTC |

If two monitors send to one bucket, give their boards different names. Otherwise samples with the same time replace each other.

A day of 16 inputs at 100 samples a second is 138 million values. Look at the limits of your InfluxDB before you send a fast recording. InfluxDB Cloud takes only so much in five minutes, and the monitor then waits as long as it is told.

This was tested with InfluxDB 2. InfluxDB 3 has the same way to write, but the dashboard needs Flux, which InfluxDB 3 Core does not have.

## Home Assistant and MQTT

The monitor can send the state of your boards to an MQTT broker. Home Assistant then shows each board by itself, and other programs can read the same messages. The monitor only sends. No message to the broker can change anything on a board.

![A board in Home Assistant, with its state and the voltages of three inputs](../.github/images/home-assistant.webp)

1. You need an MQTT broker. In Home Assistant, install the app "Mosquitto broker", add the MQTT integration, and make a user for the monitor.
2. On the computer of the monitor, run the [command for your computer](getting-started.md#5-get-a-message-when-something-is-wrong), but with `--mqtt` in place of `--alerts`.
3. Enter the address, for example `mqtt://homeassistant.local:1883`, and the name and password of that user. The monitor tries them at once, and keeps nothing if they don't work. With `mqtts://`, the connection is encrypted, and the broker needs a certificate that this computer trusts, for the name in the address. It can come from your own authority. The monitor refuses a certificate that was revoked, but not one whose authority has no answer to that question.

   If your broker limits what a user can write, allow this user `daqifi-monitor/#`, and for Home Assistant also `homeassistant/#`. A broker that knows only MQTT 3.1.1 can't tell the monitor that it refuses a message, so check there that the messages arrive.

The boards are then in Home Assistant under "Settings", "Devices & services", "MQTT". You need Home Assistant 2024.11 or newer.

Each board has its contact, its recording, its battery, the free space on its card, the time of the next collection, and "Trouble". That one is on for as long as the trouble lasts for which the monitor [sends you a message](getting-started.md#5-get-a-message-when-something-is-wrong), so you can use it in an automation. The voltages and digital inputs appear with your first recording to this computer, without the SD card. They are the newest sample every 10 seconds. While the board records to its card, they are not available.

When the monitor stops or its computer loses power, all values become "unavailable". With a loss of power, that takes up to a minute.

To stop, run the command again and leave the address empty. At its next start, the monitor takes its boards out of Home Assistant. Do the same before you change to another broker.

### The topics

`<monitor>` is a name of 8 characters, which the command shows, and `<board>` is the number of the board.

| Topic | What it has |
| --- | --- |
| `daqifi-monitor/<monitor>/status` | `online` or `offline` |
| `daqifi-monitor/<monitor>/board/<board>` | The state in JSON, at each change and at least once a minute. What the monitor does not know is `null`. |
| `daqifi-monitor/<monitor>/board/<board>/values` | `{"AI0":1.25,"DIO0":true}`, every 10 seconds while the samples come straight to this computer. With [sensors](sensors.md), also `"sensors":{"AI0":181.4}`, or `null` for a sensor without a value. |
| `homeassistant/device/daqifi_<monitor>_<board>/config` | The description for Home Assistant |

The broker keeps the newest message of each of these topics, except the values. Everyone who can write to the broker can send false messages in the name of the monitor, so give it a password.

If your broker has rules for each user, the one of the monitor must be allowed to write to `daqifi-monitor/#` and `homeassistant/device/#`. It needs no right to read.

## OPC UA

Control systems and historians in factories read machines with [OPC UA](https://opcfoundation.org/about/opc-technologies/opc-ua/). The monitor can be an OPC UA server, with a folder for each board. They can only read. Nobody can write a value or change a recording through it.

1. On the computer of the monitor, open <http://localhost:8787>, open "OPC UA for a factory" and choose "Turn on". If the other program runs on another computer, also choose "Other computers can reach it". The page shows a password once. Copy it.
2. In the other program, make a connection to `opc.tcp://<computer>:4840`, with the name or address of the computer of the monitor. The firewall of that computer has to let port 4840 through.
3. Choose the security policy `Basic256Sha256` and the mode "Sign & Encrypt". The name of the user is `daqifi`.
4. The other program asks whether you trust the certificate of "DAQiFi Monitor". Compare the fingerprint (or thumbprint) that it shows with the one on the page of the monitor. Accept the certificate only if they are the same. It stays the same after a restart.

In [Ignition](https://inductiveautomation.com/ignition/) 8.3, this is under "Connections", "OPC", "Connections", "Create", "OPC UA Connection". Under "Quick Client", you then see the values.

![Ignition shows the voltages of two inputs, the battery and the recording of a board](../.github/images/ignition.webp)

[Telegraf](https://docs.influxdata.com/telegraf/v1/input-plugins/opcua/) reads them with this configuration:

```toml
[[inputs.opcua]]
  endpoint = "opc.tcp://<computer>:4840"
  security_policy = "Basic256Sha256"
  security_mode = "SignAndEncrypt"
  auth_method = "UserName"
  username = "daqifi"
  password = "<password>"
  nodes = [
    {name="online", namespace="2", identifier_type="s", identifier="1.Online"},
    {name="ai0", namespace="2", identifier_type="s", identifier="1.AI0"},
  ]
```

### The addresses

The namespace is `https://github.com/daqifi/daqifi-monitor`. In it, `1.AI0` is the input AI0 of board 1. So the full address is `nsu=https://github.com/daqifi/daqifi-monitor;s=1.AI0`. It stays the same when you give the board another name.

| Address | What it is |
| --- | --- |
| `1.Online` | The monitor reached the board at its last look |
| `1.LastContact` | When it last did |
| `1.Battery` | The charge of the battery in percent |
| `1.RecordingWanted` | True from your start of a recording until your stop |
| `1.Recording` | True if that recording runs |
| `1.Samples` | Samples in the current file. It begins again with each file. |
| `1.LostSamples` | What is lost in the current file. Only for a recording to the card. |
| `1.CardTrouble` | True after the card failed, until it has proved that it works again |
| `1.CardFree` | Free bytes on the card, as they were after the last collection |
| `1.LastCollection`, `1.NextCollection` | When files came and will come |
| `1.Trouble` | The trouble for which the monitor [sends you a message](getting-started.md#5-get-a-message-when-something-is-wrong), or an empty text |
| `1.AI0` to `1.AI15` | The newest voltage of each analog input. Live recordings only. |
| `1.AI0Sensor` and so on | The newest value of each [sensor](sensors.md), with its name and unit. Only for inputs that have one. |
| `1.DIO0` to `1.DIO15` | True or false for each digital input. Live recordings only. |

The values are new every second. A value that the monitor does not know has a bad status and no number: "no communication" while the board is out of reach, and otherwise "out of service". So while the board records to its card, all inputs are out of service.

The server has no history and no alarms. To keep the values, use a historian. For every sample, use [InfluxDB](#influxdb).

After a restart of the monitor, it can take a minute until the port is open again.

The certificate has the name of the computer and the addresses that it had on the day when you first turned the server on. If the computer gets another address later, some programs refuse the certificate. Connect with the name of the computer then. If that does not work in your network, make a new certificate:

1. On the page of the monitor, turn OPC UA off.
2. In the [folder of the settings](getting-started.md#where-things-are), rename the folder `opcua`.
3. Turn OPC UA on again. There is a new password and a new certificate, with the addresses of today.
4. In the other program, compare the new fingerprint, accept the certificate and enter the new password.
