model "DAQiFi Monitor"

persona Owner
persona Visitor

context Board
context Recording
context Library
context Web

storyline "Record and collect" {
  slice "Connect Board" {
    ui Address Form @Owner
    command Connect Board note "slices/connect-board.md" {
      address
    }
    event Board Connected @Board {
      address
      "serial number" assigned
    }
  }

  slice "Look at Board" {
    translation Board State
    command Store Board State note "slices/look-at-board.md" {
      "battery level"
      "is recording"
      "is used by another program"
    }
    event Board Seen @Board {
      time assigned
      "battery level"
      "is recording"
      "is used by another program"
    }
  }

  slice "Show Board" {
    view Board Overview from "Board Connected", "Board Seen" note "slices/show-board.md" {
      address
      "battery level"
      "is recording"
      "is used by another program"
      time
    }
    ui Monitor Page @Owner
  }

  slice "Check Inputs" {
    ui Monitor Page @Owner
    command Check Inputs note "slices/check-inputs.md" {
      "is closed"?
    }
    event Inputs Read @Board {
      voltages assigned
      time assigned
    }
  }

  slice "Show Inputs" {
    view Input Values from "Inputs Read" note "slices/check-inputs.md" {
      voltages
      time
    }
    ui Monitor Page @Owner
  }

  slice "Start Recording" {
    ui Recording Form @Owner
    command Start Recording note "slices/start-recording.md" {
      inputs
      rate
      "collection interval"?
      label?
      "goes on after a restart"?
    }
    event Recording Started @Recording {
      inputs
      rate
      "collection interval"?
      label?
      "goes on after a restart"?
      file assigned
      time assigned
    }
  }

  slice "Show Current Recording" {
    view Current Recording from "Recording Started" note "slices/show-current-recording.md" {
      inputs
      rate
      label?
      file
      time
      "next collection"? derived
    }
    ui Monitor Page @Owner
  }

  slice "Collect Files" {
    processor Collection Clock from "Current Recording"
    command Collect Files note "slices/collect-files.md"
    event Files Collected @Library {
      files assigned
      time assigned
    }
    event Next File Started @Recording {
      file assigned
      time assigned
    }
  }

  slice "Current Recording after a collection" {
    view Current Recording again from "Next File Started"
    ui Monitor Page @Owner
  }

  slice "Show Recordings" {
    view Recordings from "Files Collected" note "slices/show-recordings.md" {
      files
      volts derived
    }
    ui Recording List @Owner
  }

  slice "Find Recording" {
    view Recordings By Month from "Files Collected" note "slices/find-recording.md" {
      month derived
      number derived
      size derived
      "free space" derived
    }
    ui Recording List @Owner
  }

  slice "Delete Month" {
    ui Month List @Owner
    command Delete Month note "slices/delete-month.md" {
      month
      mark
    }
    event Month Deleted @Library {
      month
      number assigned
      size assigned
    }
  }

  slice "Recordings By Month after a deletion" {
    view Recordings By Month again from "Month Deleted"
    ui Recording List @Owner
  }

  slice "Stop Recording" {
    ui Stop Button @Owner
    command Stop Recording note "slices/stop-recording.md"
    event Recording Stopped @Recording {
      time assigned
    }
  }

  slice "Current Recording after the stop" {
    view Current Recording again from "Recording Stopped"
    ui Monitor Page @Owner
  }
}

storyline "Go on when the board stops by itself" after "Record and collect" {
  slice "Watch Recording" {
    view Broken Recording from "Recording Started", "Board Seen" note "slices/resume-recording.md" {
      file
      "is recording"
    }
  }

  slice "Resume Recording" {
    processor Recording Guard from "Broken Recording"
    command Resume Recording note "slices/resume-recording.md"
    event Recording Resumed @Recording {
      file assigned
      time assigned
    }
  }

  slice "Current Recording after a restart" {
    view Current Recording again from "Recording Resumed"
    ui Monitor Page @Owner
  }
}

storyline "Go on when the card fails" after "Record and collect" {
  slice "Watch Card" {
    translation Board Counters
    command Store Card State note "slices/watch-card.md" {
      "bytes on the card"
      "lost data"
      "write errors"
    }
    event Card Seen @Board {
      "bytes on the card"
      "lost data"
      "write errors"
      time assigned
    }
  }

  slice "Find Failed Card" {
    view Failed Card from "Card Seen" note "slices/watch-card.md" {
      "lost data"
      time
    }
  }

  slice "Restart Card" {
    processor Card Guard from "Failed Card"
    command Restart Card note "slices/restart-card.md"
    event Card Restarted @Recording {
      file assigned
      time assigned
    }
  }

  slice "Failed Card after a restart" {
    view Failed Card again from "Card Restarted"
  }

  slice "Record without Card" {
    processor Card Substitute from "Failed Card"
    command Record without Card note "slices/record-without-card.md"
    event Recording without Card Started @Recording {
      file assigned
      time assigned
    }
  }

  slice "Show Card Trouble" {
    view Card Trouble from "Card Seen", "Card Restarted", "Recording without Card Started" note "slices/show-card-trouble.md" {
      "lost data"
      file
      time
    }
    ui Monitor Page @Owner
  }

  slice "Set Up Alerts" {
    ui Alert Form @Owner
    command Set Up Alerts note "slices/set-up-alerts.md" {
      "alert address"?
    }
    event Alerts Set Up @Recording {
      "alert address"?
      "server of the alerts" assigned
    }
  }

  slice "Show Alert Settings" {
    view Alert Settings from "Alerts Set Up" note "slices/set-up-alerts.md" {
      "server of the alerts"
    }
    ui Alert Form @Owner
  }

  slice "Alert from Monitor" {
    processor Card Alarm from "Card Trouble"
    command Alert from Monitor note "slices/alert-from-monitor.md" {
      reason
    }
    event Owner Alerted @Recording {
      reason
      time assigned
    }
  }

  slice "Card Trouble after an alert" {
    view Card Trouble again from "Owner Alerted"
    ui Monitor Page @Owner
  }

  slice "Check Recording" {
    processor Recording Checker from "Recordings"
    command Check Recording note "slices/check-recording.md" {
      files
    }
    event Recording Checked @Library {
      files
      "missing samples" assigned
    }
  }

  slice "Recordings after the check" {
    view Recordings again from "Recording Checked"
    ui Recording List @Owner
  }
}

storyline "Find the board at a new address" after "Record and collect" {
  slice "Watch Connection" {
    view Lost Board from "Board Connected", "Board Seen" note "slices/find-board-again.md" {
      "serial number"
      time
    }
  }

  slice "Find Board Again" {
    processor Board Search from "Lost Board"
    command Find Board Again note "slices/find-board-again.md" {
      "serial number"
    }
    event Board Found @Board {
      address assigned
    }
  }

  slice "Board Overview at the new address" {
    view Board Overview again from "Board Found"
    ui Monitor Page @Owner
  }
}

storyline "Copy a file of another program" after "Record and collect" {
  slice "Read Card" {
    ui Card Section @Owner
    command Read Card note "slices/read-card.md"
    event Card Read @Board {
      files assigned
    }
  }

  slice "Show Card Files" {
    view Card Files from "Card Read" note "slices/show-card-files.md" {
      files
    }
    ui Card Section @Owner
  }

  slice "Copy Card File" {
    ui Card Section @Owner
    command Copy Card File note "slices/copy-card-file.md" {
      file
    }
    event Card File Copied @Library {
      file
    }
  }

  slice "Recordings after a copy" {
    view Recordings again from "Card File Copied"
    ui Recording List @Owner
  }
}

storyline "See it on the web" after "Record and collect" {
  slice "Set Up Web Version" {
    ui Setup Questions @Owner
    command Set Up Web Version note "slices/set-up-web-version.md" {
      password
      "alert address"?
    }
    event Web Version Set Up @Web {
      "key of the monitor" assigned
      "alert address"?
    }
  }

  slice "Keep Web Settings" {
    view Web Settings from "Web Version Set Up" note "slices/set-up-web-version.md" {
      "key of the monitor"
      "alert address"?
    }
    ui Setup Answer @Owner
  }

  slice "Send Report" {
    processor Report Clock from "Board Overview", "Current Recording"
    command Send Report note "slices/send-report.md" {
      "is recording"
      "last contact"
      "names of the files"
    }
    event Report Received @Web {
      "is recording"
      "last contact"
      "names of the files"
      time assigned
    }
  }

  slice "Find Missing Recordings" {
    view Missing Recordings from "Report Received" note "slices/send-recording.md" {
      "names of the files"
    }
  }

  slice "Send Recording" {
    processor Recording Sender from "Missing Recordings"
    command Send Recording note "slices/send-recording.md" {
      file
    }
    event Recording Received @Web {
      file
    }
  }

  slice "Log In" {
    ui Login Form @Owner
    command Log In note "slices/log-in.md" {
      password
    }
    event Owner Logged In @Web {
      time assigned
    }
  }

  slice "Show Web Overview" {
    view Web Overview from "Report Received", "Recording Received", "Owner Logged In" note "slices/show-web-overview.md" {
      "is recording"
      "last contact"
      file
      time
    }
    ui Web Page @Owner
  }

  slice "Watch from the Web" {
    view Trouble from "Report Received" note "slices/send-alert.md" {
      "is recording"
      "last contact"
      time
    }
  }

  slice "Send Alert" {
    processor Watchman from "Trouble"
    command Send Alert note "slices/send-alert.md" {
      reason
    }
    event Alert Sent @Web {
      reason
      time assigned
    }
  }

  slice "Trouble after an alert" {
    view Trouble again from "Alert Sent"
  }
}

storyline "Share a recording" after "See it on the web" {
  slice "Share Recording" {
    ui Share Button @Owner
    command Share Recording note "slices/share-recording.md" {
      file
      "end date"
    }
    event Recording Shared @Web {
      file
      "end date"
      link assigned
    }
  }

  slice "List Links" {
    view Links from "Recording Shared" note "slices/share-recording.md" {
      file
      "end date"
    }
    ui Link List @Owner
  }

  slice "Show Shared Recording" {
    view Shared Recording from "Recording Shared" note "slices/show-shared-recording.md" {
      file
      link
      "end date"
    }
    ui Shared Page @Visitor
  }

  slice "End Link" {
    ui Link List @Owner
    command End Link note "slices/share-recording.md" {
      link
    }
    event Link Ended @Web {
      link
    }
  }

  slice "Links after an end" {
    view Links again from "Link Ended"
    ui Link List @Owner
  }
}

storyline "Report a recording" after "Go on when the card fails" {
  slice "Show Recording Report" {
    view Recording Report from "Files Collected", "Recording Checked" note "slices/make-report.md" {
      files
      volts derived
      "missing samples" derived
      checksums derived
    }
    ui Report Form @Owner
  }
}

storyline "Give the inputs names and units" after "Record and collect" {
  slice "Set Up Sensor" {
    ui Sensor Form @Owner
    command Set Up Sensor note "slices/set-up-sensor.md" {
      input
      name
      unit
      conversion
      "calibration date"?
    }
    event Sensor Set Up @Board {
      input
      name
      unit
      conversion
      "calibration date"?
      time assigned
    }
  }

  slice "Show Sensors" {
    view Sensors from "Sensor Set Up" note "slices/set-up-sensor.md" {
      input
      name
      unit
      conversion
      "calibration date"?
    }
    ui Sensor List @Owner
  }

  slice "Remove Sensor" {
    ui Sensor List @Owner
    command Remove Sensor note "slices/set-up-sensor.md" {
      input
    }
    event Sensor Removed @Board {
      input
      time assigned
    }
  }

  slice "Sensors after a removal" {
    view Sensors again from "Sensor Removed"
    ui Sensor List @Owner
  }
}

storyline "Hear when a value is wrong" after "Give the inputs names and units" {
  slice "Set Limit" {
    ui Limit Form @Owner
    command Set Limit note "slices/set-limit.md" {
      input
      "lowest value"?
      "highest value"?
      "seconds outside"
    }
    event Limit Set @Board {
      input
      "lowest value"?
      "highest value"?
      "seconds outside"
      time assigned
    }
  }

  slice "Show Limits" {
    view Limits from "Limit Set" note "slices/set-limit.md" {
      input
      "lowest value"?
      "highest value"?
      "seconds outside"
    }
    ui Limit List @Owner
  }

  slice "Remove Limit" {
    ui Limit List @Owner
    command Remove Limit note "slices/set-limit.md" {
      input
    }
    event Limit Removed @Board {
      input
      time assigned
    }
  }

  slice "Limits after a removal" {
    view Limits again from "Limit Removed"
  }

  slice "Watch Values" {
    processor Value Watch from "Limits"
    command Watch Values note "slices/watch-values.md" {
      input
      value
    }
    event Value Left Its Limits @Board {
      input
      value
      time assigned
    }
  }

  slice "Show Values Outside" {
    view Values Outside from "Value Left Its Limits" note "slices/watch-values.md" {
      input
      value
      time
    }
  }

  slice "Tell about Value" {
    processor Value Alarm from "Values Outside"
    command Tell about Value note "slices/watch-values.md" {
      input
      value
    }
    event Owner Told about Value @Board {
      input
      value
      time assigned
    }
  }

  slice "Values Outside after a message" {
    view Values Outside again from "Owner Told about Value"
  }

  slice "Show Alarms" {
    view Alarms from "Value Left Its Limits" note "slices/confirm-alarm.md" {
      input
      value
      time
    }
    ui Alarm List @Owner
  }

  slice "Confirm Alarm" {
    ui Alarm List @Owner
    command Confirm Alarm note "slices/confirm-alarm.md" {
      input
      "name of the person"
    }
    event Alarm Confirmed @Board {
      input
      "name of the person"
      time assigned
    }
  }

  slice "Alarms after a confirmation" {
    view Alarms again from "Alarm Confirmed"
    ui Alarm List @Owner
  }
}

storyline "Look after several boards" after "Record and collect" {
  slice "Add Board" {
    ui Boards List @Owner
    command Add Board note "slices/add-board.md" {
      address
      name?
    }
    event Board Added @Board {
      address
      name?
      "serial number" assigned
      number assigned
    }
  }

  slice "Show Boards" {
    view Boards from "Board Added", "Board Seen" note "slices/show-boards.md" {
      number
      name?
      address
      "is recording"
    }
    ui Boards List @Owner
  }

  slice "Remove Board" {
    ui Boards List @Owner
    command Remove Board note "slices/remove-board.md" {
      number
    }
    event Board Removed @Board {
      number
    }
  }

  slice "Boards after a removal" {
    view Boards again from "Board Removed"
    ui Boards List @Owner
  }
}

storyline "Show the values in other programs" after "Go on when the card fails" {
  slice "Offer Values" {
    ui Values Form @Owner
    command Offer Values note "slices/offer-values.md" {
      port?
      "for other computers"?
    }
    event Values Offered @Recording {
      port?
      "for other computers"?
      token assigned
    }
  }

  slice "Show Offer" {
    view Offer from "Values Offered" note "slices/offer-values.md" {
      port
      "for other computers"
    }
    ui Values Form @Owner
  }

  slice "Read Values" {
    view Values from "Values Offered", "Board Seen", "Recording Started", "Recording without Card Started" note "slices/read-values.md" {
      "is recording"
      "battery level"
      file
      time
    }
    ui Dashboard @Owner
  }

  slice "Set Up Influx" {
    ui Command Line @Owner
    command Set Up Influx note "slices/set-up-influx.md" {
      "address of the database"?
      token?
      "also earlier recordings"?
    }
    event Influx Set Up @Recording {
      "address of the database"?
      "also earlier recordings"?
    }
  }

  slice "Show Database" {
    view Database from "Influx Set Up" note "slices/set-up-influx.md" {
      "address of the database"
    }
    ui Monitor Page @Owner
  }

  slice "Find Unsent Files" {
    view Unsent Files from "Influx Set Up", "Recording Checked" note "slices/send-samples.md" {
      files
      "also earlier recordings"
    }
  }

  slice "Send Samples" {
    processor Sample Sender from "Unsent Files"
    command Send Samples note "slices/send-samples.md" {
      files
    }
    event Samples Sent @Library {
      files
      time assigned
    }
  }

  slice "Unsent Files after a sending" {
    view Unsent Files again from "Samples Sent"
  }

  slice "Set Up MQTT" {
    ui Command Line @Owner
    command Set Up MQTT note "slices/set-up-mqtt.md" {
      "address of the broker"?
      "name and password"?
    }
    event MQTT Set Up @Recording {
      "address of the broker"?
    }
  }

  slice "Show Broker" {
    view Broker from "MQTT Set Up" note "slices/set-up-mqtt.md" {
      "address of the broker"
    }
    ui Monitor Page @Owner
  }

  slice "Find News" {
    view News from "MQTT Set Up", "Board Seen", "Recording Started", "Recording without Card Started" note "slices/send-values.md" {
      "is recording"
      "battery level"
      file
    }
  }

  slice "Send Values" {
    processor Value Sender from "News"
    command Send Values note "slices/send-values.md" {
      "is recording"
      "battery level"
      file
    }
    event Values Sent @Recording {
      "is recording"
      "battery level"
      file
      time assigned
    }
  }

  slice "News after a message" {
    view News again from "Values Sent"
  }

  slice "Offer OPC UA" {
    ui OPC UA Form @Owner
    command Offer OPC UA note "slices/offer-opc-ua.md" {
      port?
      "for other computers"?
    }
    event OPC UA Offered @Recording {
      port?
      "for other computers"?
      password assigned
    }
  }

  slice "Show OPC UA" {
    view OPC UA Offer from "OPC UA Offered" note "slices/offer-opc-ua.md" {
      port
      "for other computers"
    }
    ui OPC UA Form @Owner
  }

  slice "Read OPC UA" {
    view OPC UA Values from "OPC UA Offered", "Board Seen", "Recording Started", "Recording without Card Started" note "slices/read-opc-ua.md" {
      "is recording"
      "battery level"
      file
      time
    }
    ui Control System @Owner
  }
}
