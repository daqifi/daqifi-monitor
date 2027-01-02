# Give the inputs names and units

A board measures volts. With a sensor set up, the monitor shows "Oven 2, 181.4 °C" in place of "AI3, 2.27 V": in the charts, in the tables and in the [other programs](other-programs.md). The volts stay beside it, so you can always calculate again.

![The sensors of a board on the page of the monitor, and the chart of a recording in °C](../.github/images/sensors.webp)

1. On the page of the monitor, open "Sensors".
2. Choose the input, and give the sensor a name and a unit.
3. Choose what is connected, and fill in its numbers.
4. Open "Check the inputs" to see the volts and the new value side by side. It works while the board does not record.
5. If you compared it with something known, add the day. Each recording keeps it.

**Each file keeps the sensors that it began with.** If you change one during a recording, the change counts from the next file. To begin one at once, choose "Collect now". Files that are on the computer already never change.

## Which one to choose

| What is connected | Choose | What you need |
| --- | --- | --- |
| A pressure sensor, a load cell with its amplifier, an LM35, or anything else with a straight line | a sensor with two known points | Two voltages and the value of each, from the data sheet or measured |
| A transmitter with 4 to 20 mA | a 4 to 20 mA transmitter | The resistor from the input to GND, and the values at 4 mA and 20 mA |
| An NTC thermistor from the input to GND, with a fixed resistor to the supply | an NTC thermistor to GND | R25 and Beta from the data sheet, the fixed resistor, the voltage of the supply |
| The same two parts the other way around | an NTC thermistor to the supply | The same |
| A voltage that you want to see as it is | a voltage, only with a name | Nothing |

Measure the voltages of the two points with the board itself, with "Check the inputs". Then its errors are in them already.

An input of a Nyquist 1 has a resistance of 20 kΩ to GND by its schematic. That lowers the voltage of a thermistor or of a 4 to 20 mA resistor a little. The monitor calculates with it, so enter the numbers of your parts as they are.

## When a wire breaks

- A thermistor with a broken wire has no value that makes sense. The chart has a gap, and the cell in the table is empty. If the voltage is still possible for the thermistor, the value is far too cold.
- A 4 to 20 mA transmitter with a broken wire shows a value below the one at 4 mA.

Set an [alarm](#alarms) to hear about it. A sensor without a value is an alarm too.

## Alarms

The monitor can tell you when a value is wrong: "Oven 2 is 212.4 °C, above the limit of 200 °C since 14:05."

1. Under "Sensors", choose "Alarm" at the sensor.
2. Give the lowest good value, the highest one, or both.
3. Choose for how many seconds the value has to be outside. That keeps a door that is open for a moment from being an alarm.
4. Under "Messages when something is wrong", set up where the message goes, if you have not done so yet. Without an address, the alarm is only on the page.

The message has the name of the board if there are several, the name of the sensor, its value and the limit. It comes again every 15 minutes until somebody writes a name on the page and chooses "Confirm", or the value is good again. Then one last message says so.

The page keeps the newest 2,000 alarms, with the farthest value, and who confirmed them and when. "Save all alarms as CSV" gives you the whole list.

What to know:

- **How fast it is depends on where you record.** With a recording to this computer, the alarm comes some seconds after the time that you chose. With a recording to the SD card, the monitor sees the values only when it collects the files. The message then says from when to when the value was outside.
- The monitor compares the mean of each second. A shorter peak is in the recording, but it is no alarm.
- An alarm is over when the value was inside for a minute.
- Only an input that is being recorded has alarms.
- If this computer has no power or no internet, no message can come from it.
- This is no safety device. Do not let it be the only thing that protects a person or a machine.

## Where you find the values

| Where | What is new |
| --- | --- |
| The charts, also in a shared page | The name, the unit, and the setup with its day |
| The CSV table | A column `Oven 2 (°C)` right after `AI3 (V)` |
| Prometheus | `daqifi_sensor_value` with `input`, `sensor` and `unit` |
| InfluxDB | A field `Oven 2 (°C)` beside `AI3` |
| MQTT | `"sensors":{"AI3":181.4}` in the message with the values. Home Assistant shows "Oven 2" in °C. |
| OPC UA | `1.AI3Sensor`, with the name and the unit of the sensor |
