#!/bin/sh
# Starts DAQiFi Monitor and keeps the Mac awake until this window is closed.
cd "$(dirname "$0")" || exit 1
if ! command -v dotnet >/dev/null; then
  PATH="$PATH:/usr/local/share/dotnet:/opt/homebrew/bin:$HOME/.dotnet"
fi
exec caffeinate -dims dotnet Daqifi.Monitor.dll "$@"
