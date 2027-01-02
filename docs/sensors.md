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

The monitor does not send a message about a value. For that, use an alert in Grafana or an automation in Home Assistant.

## Where you find the values

| Where | What is new |
| --- | --- |
| The charts, also in a shared page | The name, the unit, and the setup with its day |
| The CSV table | A column `Oven 2 (°C)` right after `AI3 (V)` |
| Prometheus | `daqifi_sensor_value` with `input`, `sensor` and `unit` |
| InfluxDB | A field `Oven 2 (°C)` beside `AI3` |
| MQTT | `"sensors":{"AI3":181.4}` in the message with the values. Home Assistant shows "Oven 2" in °C. |
| OPC UA | `1.AI3Sensor`, with the name and the unit of the sensor |
