#!/bin/sh
# Builds the package for Debian, Ubuntu and Raspberry Pi OS: sh packaging/linux/build.sh x64|arm64
# It needs no .NET on the computer that runs it. The result is in out/.
set -eu
cd "$(dirname "$0")/../.."
case "$1" in
  x64) arch=amd64 ;;
  arm64) arch=arm64 ;;
  *) echo "Give x64 or arm64." >&2; exit 1 ;;
esac
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Daqifi.Monitor/Daqifi.Monitor.csproj)
root="out/linux-$1"
rm -rf "$root"
mkdir -p "$root/DEBIAN" "$root/usr/lib/daqifi-monitor" "$root/usr/bin" "$root/usr/lib/systemd/system" "$root/usr/lib/udev/rules.d" \
  "$root/usr/share/doc/daqifi-monitor"
dotnet publish src/Daqifi.Monitor -c Release -r "linux-$1" --self-contained -p:DebugType=none -o "$root/usr/lib/daqifi-monitor"
cp packaging/linux/daqifi-monitor "$root/usr/bin/"
cp packaging/linux/daqifi-monitor.service "$root/usr/lib/systemd/system/"
cp packaging/linux/60-daqifi-monitor.rules "$root/usr/lib/udev/rules.d/"
cp LICENSE "$root/usr/share/doc/daqifi-monitor/copyright"
cp packaging/linux/postinst packaging/linux/prerm packaging/linux/postrm "$root/DEBIAN/"
find "$root" -type d -exec chmod 755 {} +
find "$root/usr" -type f -exec chmod 644 {} +
chmod 755 "$root/usr/bin/daqifi-monitor" "$root/usr/lib/daqifi-monitor/Daqifi.Monitor" "$root/DEBIAN/postinst" "$root/DEBIAN/prerm" "$root/DEBIAN/postrm"
cat > "$root/DEBIAN/control" <<CONTROL
Package: daqifi-monitor
Version: $version
Architecture: $arch
Maintainer: DAQiFi <support@daqifi.com>
Installed-Size: $(du -sk "$root/usr" | cut -f1)
Depends: adduser, ca-certificates, libc6 (>= 2.27), libgcc-s1, libssl3 | libssl3t64 | libssl4, libstdc++6, tzdata
Section: science
Priority: optional
Homepage: https://github.com/daqifi/daqifi-monitor
Description: Records on a DAQiFi board and collects the recordings
 DAQiFi Monitor records on the SD card of a DAQiFi Nyquist board, and copies
 the files to this computer over USB or the network. Its page is at
 http://localhost:8787 on this computer.
CONTROL
dpkg-deb --root-owner-group --build "$root" "out/daqifi-monitor_${version}_$arch.deb"
