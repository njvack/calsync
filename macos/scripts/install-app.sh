#!/bin/bash
# Builds Calsync (Release) and installs it in /Applications.
set -euo pipefail
cd "$(dirname "$0")/.."

if [ ! -f Config/Local.xcconfig ]; then
    echo "Missing Config/Local.xcconfig. Copy Config/Local.xcconfig.example and set DEVELOPMENT_TEAM." >&2
    exit 1
fi

xcodebuild -project Calsync.xcodeproj -scheme Calsync -configuration Release \
    -derivedDataPath build/DerivedData -allowProvisioningUpdates build

osascript -e 'quit app "Calsync"' 2>/dev/null || true
rm -rf /Applications/Calsync.app
cp -R build/DerivedData/Build/Products/Release/Calsync.app /Applications/
open /Applications/Calsync.app
echo "Installed /Applications/Calsync.app"
