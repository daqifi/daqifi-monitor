#!/bin/sh
# Starts DAQiFi Monitor and keeps the Mac awake until this window is closed.
cd "$(dirname "$0")" || exit 1
exec caffeinate -dims ./Daqifi.Monitor "$@"
