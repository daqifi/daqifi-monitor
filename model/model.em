model "DAQiFi Monitor"

persona Owner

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

  slice "Start Recording" {
    ui Recording Form @Owner
    command Start Recording note "slices/start-recording.md" {
      inputs
      rate
      "collection interval"?
      label?
    }
    event Recording Started @Recording {
      inputs
      rate
      "collection interval"?
      label?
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

storyline "Without a computer beside the board" after "Record and collect" {
  slice "Set up Door" {
    ui Server Terminal @Owner
    command Make Board Key note "slices/set-up-door.md"
    event Board Key Made @Board {
      key assigned
    }
  }

  slice "Show Board Key" {
    view Board Key from "Board Key Made" note "slices/set-up-door.md" {
      key
    }
    ui Server Terminal @Owner
  }

  slice "Receive Board" {
    translation Board Call
    command Receive Board note "slices/receive-board.md" {
      "serial number"
      proof
    }
    event Board Came In @Board {
      "serial number"
    }
  }

  slice "Show Found Boards" {
    view Found Boards from "Board Came In" note "slices/receive-board.md" {
      "serial number"
    }
    ui Address Form @Owner
  }
}
