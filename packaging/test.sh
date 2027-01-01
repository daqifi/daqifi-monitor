#!/bin/bash
# Installs a package, records with it, updates it during the recording, and removes it:
#   bash packaging/test.sh linux|mac|windows <package> <package of a newer version>
# It changes the computer, so it is for the machines of GitHub. The board is the simulated one of the demo.
set -euo pipefail
system=$1 old=$2 new=$3
page=http://localhost:8787
work=$(mktemp -d)

case "$system" in
  linux)
    program=/usr/lib/daqifi-monitor/Daqifi.Monitor data=/var/lib/daqifi-monitor
    install() { sudo apt-get install -y "$(realpath "$1")"; }
    remove() { sudo apt-get purge -y daqifi-monitor; }
    log() { sudo journalctl --no-pager -u daqifi-monitor | tail -50; }
    ;;
  mac)
    program="$HOME/Library/Application Support/DAQiFi Monitor/app/Daqifi.Monitor" data="$HOME/DAQiFi Monitor"
    install() {
      rm -rf "$work/unpacked"
      unzip -q "$1" -d "$work/unpacked"
      sh "$work/unpacked/DAQiFi Monitor/install.command"
    }
    remove() { sh "$work/unpacked/DAQiFi Monitor/uninstall.command"; }
    log() { tail -50 "$HOME/Library/Logs/DAQiFi Monitor.log"; }
    ;;
  windows)
    # Git Bash takes /VERYSILENT for a path of its own, and programs of Windows don't know those paths.
    export MSYS_NO_PATHCONV=1
    work=$(cygpath -m "$work")
    program="/c/Program Files/DAQiFi Monitor/program/Daqifi.Monitor.exe" data="/c/ProgramData/DAQiFi Monitor"
    install() { "$(realpath "$1")" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS=desktop; }
    remove() { "/c/Program Files/DAQiFi Monitor/unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART; }
    log() { powershell -NoProfile -Command "Get-WinEvent -LogName Application -MaxEvents 30 | Format-List TimeCreated, ProviderName, Message"; }
    ;;
esac

say() { printf '\n== %s\n' "$*"; }
fail() { say "FAILED: $*"; curl -s "$page/api/state" || true; echo; log; exit 1; }
state() { curl -sf "$1/api/state"; }
send() { curl -sS --max-time 90 -X POST -H 'X-DAQiFi-Monitor: 1' -H 'Content-Type: application/json' -d "$2" -o "$work/answer" -w '%{http_code}' "$page/api/$1"; }
do_it() { local code; code=$(send "$1" "$2"); [ "$code" = 200 ] || { cat "$work/answer"; fail "$1 answered $code"; }; }
wait_for() {
  local what=$1 i
  shift
  for i in $(seq 90); do
    if "$@" >/dev/null 2>&1; then return; fi
    sleep 1
  done
  fail "$what"
}
page_is_there() { [[ $(curl -s "$page/") == *'<title>DAQiFi Monitor</title>'* ]]; }
page_is_gone() { ! curl -s -o /dev/null "$page/"; }
version_of() { basename "$1" | sed -E 's/.*[-_]([0-9]+\.[0-9]+\.[0-9]+)[-_.].*/\1/'; }
is_recording() { state $page | jq -e '.monitor.current != null'; }
is_complete() { state $page | jq -e '[.recordings[] | select(.label == "Package test")] | length == 1 and .[0].health.state == "Complete"'; }

say "Install $(version_of "$old")"
install "$old"
wait_for "the page does not come" page_is_there
[ "$("$program" --version | tr -d '\r')" = "$(version_of "$old")" ] || fail "another version is installed"

say "Record with the simulated board"
# A copy, because the update replaces the installed one.
cp -R "$(dirname "$program")" "$work/copy"
"$work/copy/$(basename "$program")" --demo --data "$work/demo" --port 8790 >"$work/demo.log" 2>&1 &
demo=$!
trap 'kill $demo 2>/dev/null || true' EXIT
wait_for "the demo does not start" state http://localhost:8790
do_it board "{\"host\":\"127.0.0.1\",\"port\":$(state http://localhost:8790 | jq .monitor.port)}"
do_it start '{"channels":[0,1],"rateHz":10,"label":"Package test"}'
is_recording >/dev/null || fail "nothing records"
if [ "$system" = windows ]; then
  wait_for "Windows can go to sleep during the recording" sh -c 'powercfg /requests | grep -q "DAQiFi Monitor collects"'
fi

say "Update to $(version_of "$new")"
install "$new"
wait_for "the page does not come back" page_is_there
[ "$("$program" --version | tr -d '\r')" = "$(version_of "$new")" ] || fail "the update did not install"
is_recording >/dev/null || fail "the update has lost the recording"

if [ "$system" = mac ]; then
  for fault in "exit 1" 'if [ "$1" != --help ]; then exit 1; fi'; do
    say "An update whose program says: $fault"
    rm -rf "$work/broken"
    cp -R "$work/unpacked" "$work/broken"
    printf '#!/bin/sh\n%s\n' "$fault" > "$work/broken/DAQiFi Monitor/Daqifi.Monitor"
    if sh "$work/broken/DAQiFi Monitor/install.command"; then fail "the broken update says that all is well"; fi
    wait_for "the version from before does not run" page_is_there
    [ "$("$program" --version)" = "$(version_of "$new")" ] || fail "the version from before is gone"
  done
fi

if [ "$system" = linux ]; then
  say "An update leaves a stopped monitor stopped"
  sudo systemctl stop daqifi-monitor
  sudo apt-get install -y --reinstall "$(realpath "$new")" >/dev/null
  if systemctl is-active daqifi-monitor; then fail "the update has started it"; fi
  say "An update restarts one that was started by hand"
  sudo systemctl disable --quiet daqifi-monitor
  sudo systemctl start daqifi-monitor
  before=$(systemctl show -P MainPID daqifi-monitor)
  sudo apt-get install -y --reinstall "$(realpath "$new")" >/dev/null
  [ "$(systemctl show -P MainPID daqifi-monitor)" != "$before" ] || fail "the old program still runs"
  if systemctl is-enabled daqifi-monitor; then fail "the update has changed the start with the computer"; fi
  wait_for "the page does not come back" page_is_there
fi

if [ "$system" = windows ]; then
  say "Only administrators and the service can read the settings, also after an update"
  settings='C:\ProgramData\DAQiFi Monitor'
  icacls "$settings" /grant '*S-1-5-32-545:(OI)(CI)F' >/dev/null
  icacls "$settings\\monitor.json" /grant '*S-1-5-32-545:F' >/dev/null
  install "$new"
  powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/test-rights.ps1 || fail "the rights are wrong"
  wait_for "the page does not come back" page_is_there

  say "An installation whose service can't start says so"
  net stop DAQiFiMonitor
  python -m http.server 8787 --bind 127.0.0.1 >/dev/null &
  other=$!
  # Its start can take longer than the one of the service, and then the service gets the port.
  other_is_there() { curl -s --max-time 5 http://127.0.0.1:8787/ | grep -q 'Directory listing'; }
  wait_for "the other program does not get the port" other_is_there
  if install "$new"; then fail "the installer says that all is well"; fi
  kill $other
  install "$new"
  wait_for "the page does not come back" page_is_there
fi

say "Stop, and collect the file"
# Also after a restart, the monitor has to know that this recording is its own.
do_it stop '{}'
wait_for "the file is not complete" is_complete
state $page | jq '.recordings'

say "Remove"
remove
wait_for "the page is still there" page_is_gone
if [ "$system" = linux ]; then list() { sudo ls "$1"; }; else list() { ls "$1"; }; fi
list "$data/recordings"
[ "$(list "$data/recordings" | grep -c '\.bin$')" -ge 1 ] || fail "the recording is gone"
[ ! -e "$program" ] || fail "the program is still there"

if [ "$system" = windows ]; then
  say "The folder that is left, with something in it that is not from the monitor"
  powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/test-folder.ps1 -Package "$(cygpath -w "$(realpath "$new")")" -AfterRemoval \
    || fail "the installer does not leave the folder as it is"
  say "Install it again, with the recordings from before"
  install "$new" || fail "it does not install again"
  wait_for "the page does not come" page_is_there
  wait_for "the recording is not on the page" is_complete
  powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/test-rights.ps1 || fail "the rights are wrong"
  remove
  wait_for "the page is still there" page_is_gone
fi

say "All good"
