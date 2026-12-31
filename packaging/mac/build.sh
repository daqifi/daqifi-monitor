#!/bin/sh
# Builds the package for a Mac: sh packaging/mac/build.sh arm64|x64
# It needs no .NET on the Mac that runs it. The result is in out/.
set -eu
cd "$(dirname "$0")/../.."
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Daqifi.Monitor/Daqifi.Monitor.csproj)
folder="out/mac-$1/DAQiFi Monitor"
rm -rf "out/mac-$1"
dotnet publish src/Daqifi.Monitor -c Release -r "osx-$1" --self-contained -p:DebugType=none -o "$folder"
cp packaging/mac/*.command LICENSE "$folder/"
chmod 755 "$folder"/*.command "$folder/Daqifi.Monitor"
rm -f "out/DAQiFi-Monitor-$version-mac-$1.zip"
(cd "out/mac-$1" && zip -qry "../DAQiFi-Monitor-$version-mac-$1.zip" "DAQiFi Monitor")
