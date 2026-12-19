#!/usr/bin/env bash
# Builds the plugin and packages it for Jellyfin.
# Needs the .NET 10 SDK (https://dotnet.microsoft.com/download).
# Usage: ./build.sh [version] [jellyfin]   e.g. ./build.sh 1.1.2.12 12   or   ./build.sh 1.1.2.11 10.11
# The second argument picks the Jellyfin line to build for: 12 (default, .NET 10) or 10.11 (.NET 9).
set -euo pipefail
cd "$(dirname "$0")"

VERSION="${1:-1.0.0.0}"
JELLYFIN="${2:-12}"
case "$JELLYFIN" in
    12)    ABI="12.0.0.0" ;;
    10.11) ABI="10.11.0.0" ;;
    *) echo "Unknown Jellyfin line '$JELLYFIN' (use 12 or 10.11)"; exit 1 ;;
esac
OUT="dist/Stream_Monitor_${VERSION}"
rm -rf "$OUT" "$OUT-build" "dist/stream-monitor_${VERSION}.zip"
mkdir -p "$OUT"

dotnet publish Jellyfin.Plugin.StreamMonitor/Jellyfin.Plugin.StreamMonitor.csproj -c Release \
    -p:JellyfinTarget="$JELLYFIN" -p:AssemblyVersion="$VERSION" -p:FileVersion="$VERSION" -o "$OUT-build"
cp "$OUT-build/Jellyfin.Plugin.StreamMonitor.dll" "$OUT/"
rm -rf "$OUT-build"
cp assets/logo.png "$OUT/logo.png"

# meta.json lets Jellyfin show the logo on the Plugins page.
cat > "$OUT/meta.json" <<JSON
{
  "category": "General",
  "guid": "124b57a5-d96b-4254-98c9-bddb8bf47e79",
  "name": "Stream Monitor",
  "description": "Shows everything streaming from Jellyfin on one dashboard page and as a Live TV channel for your TV: one line per stream (Live TV, recordings and local media), with pause, stop and message buttons, and a searchable playback history.",
  "overview": "Everything streaming from Jellyfin on one dashboard page and as a Live TV channel on your TV, with a playback history.",
  "owner": "tescophil",
  "targetAbi": "${ABI}",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "${VERSION}",
  "status": "Active",
  "autoUpdate": true,
  "imagePath": "logo.png",
  "assemblies": [ "Jellyfin.Plugin.StreamMonitor.dll" ]
}
JSON

# Release zip: files at the top level (what a Jellyfin plugin repository expects).
( cd "$OUT" && zip -r "../stream-monitor_${VERSION}.zip" . )
echo
echo "Built dist/stream-monitor_${VERSION}.zip for Jellyfin ${JELLYFIN}   (md5: $(md5sum "dist/stream-monitor_${VERSION}.zip" | cut -d' ' -f1))"
echo "Manual install: copy the folder $OUT into Jellyfin's plugins directory and restart Jellyfin."
