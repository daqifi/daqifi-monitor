---
schemaVersion: 1
pattern: state-change
swimlane: Owner → Board
status: draft
version: 1
covers: remove-sensor, show-sensors
---

# Set up a sensor

The owner sees “Oven 2, 181.4 °C” in place of “AI3, 2.27 V”, on the page, in the tables and in every connected program.

## Invariants

- INV-156 — Never change what was measured. The file stays as it came from the board, and each table and each program still gets the volts.
- INV-157 — Each file keeps the sensors of its inputs as they were at its start, with the date of the calibration. A change or a removal counts from the next file, and no file that is here changes. Say that to the owner, and write each change into the list of events.
- INV-158 — Refuse a setup that has no answer: two equal points, a resistor of 0 Ω, a unit that does not fit, or a name that an input or another sensor of this board has.
- INV-176 — Replace a sensor only if the owner chose to change this one, as it is now, or says yes to a question that names both. Check it at the moment of saving, because another page can have changed it. After a sensor is saved, the form goes on with the next input that has none.
- INV-159 — Show no value for a voltage that the sensor can't give, for example that of a thermistor with a broken wire. Never show a value in its place.
- INV-160 — Each value of a sensor goes out with its name and its unit, and by the setup of the file that runs. Other programs get it under the same rules as the volts ([INV-129](read-values.md), [INV-131](read-values.md)).

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| `AI3` has a sensor with 1 V as 0 °C and 5 V as 200 °C | The owner saves the table of a recording | Write `AI3 (V)` and after it `Oven 2 (°C)`. 2.5 V is 75 °C. |
| A recording runs, with a new file each hour | The owner corrects a point of the sensor | The file that runs keeps the old points. The next one has the new ones. |
| The thermistor of `AI4` is not connected | The owner opens the chart | Leave a gap in the chart, and the cell in the table empty. The volts are there. |
| `AI3` is "Oven 2" | The owner gives `AI4` the name "oven 2" | Refuse, and say that `AI3` has it. |
| `AI3` is "Oven 2" | The owner saves "Pump" for `AI3` without choosing "Change" | Ask whether "Pump" replaces "Oven 2". |
| `AI4` has no sensor, and the page is open twice | The owner saves "Tank" in one and at once "Valve" in the other, both for `AI4` | Save "Tank". Ask in the other page whether "Valve" replaces it. |
| A board is replaced by another one at the same place | The owner connects the new one | Keep the sensors, and say that the owner has to check them. |

## The conversions

- Two points: a straight line through them, for every sensor that has one.
- 4 to 20 mA: the current flows through a resistor from the input to GND.
- NTC thermistor, to GND or to the supply: the Beta formula, with R25, Beta, the fixed resistor and the supply.
- Only a name: the value stays in volts.

An input of a Nyquist 1 has 20 kΩ to GND by its schematic. That changes the voltage of a sensor that is a resistor, so the last three circuits are calculated with it. Two points that the owner measured with the board have it in them already.

## Limits

- Only analog inputs have sensors.
- A wrong setup stays in the files that were recorded with it. The volts are in their tables, so the value can be calculated again.
- A 4 to 20 mA transmitter with a broken wire gives a value below the one at 4 mA. The monitor does not warn about it.

## Open question

Should the owner be able to apply a corrected sensor to the files that are here already? The first version does not, so that a value that someone has seen or sent never changes.
