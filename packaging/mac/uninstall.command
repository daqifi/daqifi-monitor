#!/bin/sh
# Stops DAQiFi Monitor and takes the program away. The recordings and settings stay.
launchctl bootout "gui/$(id -u)/com.daqifi.monitor" 2>/dev/null
rm -f "$HOME/Library/LaunchAgents/com.daqifi.monitor.plist"
rm -rf "$HOME/Library/Application Support/DAQiFi Monitor"
rm -f "$HOME/Library/Logs/DAQiFi Monitor.log"
echo "DAQiFi Monitor is gone from this Mac. The recordings are still in: $HOME/DAQiFi Monitor"
