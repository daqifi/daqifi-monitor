#!/bin/sh
# Installs DAQiFi Monitor for this user of the Mac. It then starts at each login,
# starts again after a crash, and keeps the Mac awake while it runs.
# If you quit it, it comes back. uninstall.command stops it for good.
# It takes macOS's download mark off its own copy, which macOS would not start otherwise.
# Run it again to update. The recordings and settings are not touched.
set -eu
from=$(cd "$(dirname "$0")" && pwd)
home="$HOME/Library/Application Support/DAQiFi Monitor"
agent="$HOME/Library/LaunchAgents/com.daqifi.monitor.plist"
log="$HOME/Library/Logs/DAQiFi Monitor.log"
service="gui/$(id -u)/com.daqifi.monitor"

if [ ! -f "$from/Daqifi.Monitor" ]; then
  echo "Run this file from the unpacked folder of DAQiFi Monitor."
  exit 1
fi

# An installation that broke off has left the old program there.
if [ -d "$home/app.old" ] && [ ! -d "$home/app" ]; then mv "$home/app.old" "$home/app"; fi

# First make sure that the new program runs here. Until then, the old one goes on.
# A program that starts by itself can't ask for access to Downloads, so it gets its own folder.
rm -rf "$home/app.new"
mkdir -p "$home/app.new" "$(dirname "$agent")" "$(dirname "$log")"
cp -R "$from/." "$home/app.new/"
xattr -dr com.apple.quarantine "$home/app.new" 2>/dev/null || true
if ! "$home/app.new/Daqifi.Monitor" --help >/dev/null; then
  rm -rf "$home/app.new"
  echo "This package does not run on this Mac. Take the one for $(uname -m). Nothing has changed."
  exit 1
fi

cat > "$home/app.new/run.sh" <<'RUN'
#!/bin/sh
cd "$(dirname "$0")" || exit 1
# Awake as long as this process lives. The display may turn off.
caffeinate -ims -w $$ &
# This text goes to the log. Begin it anew when it has more than 10 MB.
log="$HOME/Library/Logs/DAQiFi Monitor.log"
if [ "$(wc -c < "$log")" -gt 10000000 ]; then : > "$log"; fi
exec ./Daqifi.Monitor
RUN

text() { printf '%s' "$1" | sed 's/&/\&amp;/g; s/</\&lt;/g; s/>/\&gt;/g'; }
cat > "$agent" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>com.daqifi.monitor</string>
  <key>ProgramArguments</key>
  <array><string>/bin/sh</string><string>$(text "$home/app/run.sh")</string></array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>ThrottleInterval</key><integer>30</integer>
  <key>ExitTimeOut</key><integer>60</integer>
  <key>ProcessType</key><string>Interactive</string>
  <key>StandardOutPath</key><string>$(text "$log")</string>
  <key>StandardErrorPath</key><string>$(text "$log")</string>
</dict>
</plist>
PLIST

stop() { launchctl bootout "$service" 2>/dev/null || true; }
page() { curl -s http://127.0.0.1:8787/; }

start() {
  # Right after a stop, macOS can refuse to start the same program again.
  tries=0
  until launchctl bootstrap "gui/$(id -u)" "$agent"; do
    tries=$((tries + 1))
    if [ "$tries" -ge 10 ]; then return 1; fi
    sleep 3
  done
  tries=0
  until page | grep -q '<title>DAQiFi Monitor</title>'; do
    tries=$((tries + 1))
    if [ "$tries" -ge 60 ]; then return 1; fi
    sleep 1
  done
}

stop
tries=0
while page >/dev/null; do
  tries=$((tries + 1))
  if [ "$tries" -ge 60 ]; then
    rm -rf "$home/app.new"
    if [ -d "$home/app" ]; then launchctl bootstrap "gui/$(id -u)" "$agent" || true; fi
    echo "Another program uses port 8787. If DAQiFi Monitor runs in a window, close it. Then run this again."
    exit 1
  fi
  sleep 1
done

rm -rf "$home/app.old"
if [ -d "$home/app" ]; then mv "$home/app" "$home/app.old"; fi
mv "$home/app.new" "$home/app"
if ! start; then
  echo "DAQiFi Monitor did not start. The reason is at the end of: $log"
  if [ -d "$home/app.old" ]; then
    stop
    rm -rf "$home/app"
    mv "$home/app.old" "$home/app"
    if start; then
      echo "The version from before runs again."
    else
      echo "The version from before did not start either. Restart the Mac."
    fi
  fi
  exit 1
fi
rm -rf "$home/app.old"
echo "DAQiFi Monitor runs, and starts at each login. Its page: http://localhost:8787"
echo "If you quit it, it comes back. To stop it for good, run uninstall.command."
