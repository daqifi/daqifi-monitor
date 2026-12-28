model "DAQiFi Monitor"

persona Owner

context Board
context Recording
context Library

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
