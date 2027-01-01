# Show your boards in other programs

The monitor can give the state of your boards, and some of their values, to other programs. This is off until you turn it on. No program can change anything through it.

## Which values come when

It depends on where you record to:

| Record to | State of the board | Voltages |
| --- | --- | --- |
| The SD card of the board | Live, at most a minute old | With each collected file, at the earliest every 5 minutes. The board refuses to give a voltage while it records to its card. |
| This computer, without the card | Live, at most a minute old | Live |

A recording without the card stops when the connection does. So use the card for data that you can't lose, and this computer when you want to see the values at once.

## Grafana and Prometheus

[Prometheus](https://prometheus.io) asks the monitor for values every few seconds and keeps them. [Grafana](https://grafana.com/grafana/) draws them.

![The dashboard in Grafana: the state of a board over time, and the voltages of three inputs](../.github/images/grafana.webp)

Prometheus keeps only what it reads at that moment. So it gets the voltages of a recording to this computer, but not those of a file that comes later from the SD card. At 15 seconds between two readings, it does not get each sample either. All samples are in the recording itself.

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
| `daqifi_digital_input` | 0 or 1 for each digital input, with `input` as `DIO0`. Live recordings only. |

To get an alert from Grafana when a board should record and does not, use this rule: `daqifi_recording_wanted == 1 unless daqifi_recording_running == 1`. The monitor can also [send you a message](getting-started.md#5-get-a-message-when-something-is-wrong) by itself.
