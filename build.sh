#!/bin/bash
# Builds "LoopKing.app" for Apple silicon and Intel. Needs only: xcode-select --install
set -e
cd "$(dirname "$0")"
APP="LoopKing.app"
WORK="$(mktemp -d)"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

for ARCH in arm64 x86_64; do
  echo "Compiling for $ARCH..."
  FLAGS="-O3 -std=c++17 -arch $ARCH -mmacosx-version-min=12.0 -Ithird_party"
  clang++ $FLAGS -c core.cpp -o "$WORK/core-$ARCH.o"
  clang++ $FLAGS -w -c third_party/single/RubberBandSingle.cpp -o "$WORK/rb-$ARCH.o"
  swiftc -O -parse-as-library -target "$ARCH-apple-macos12.0" \
    -import-objc-header core.h App.swift "$WORK/core-$ARCH.o" "$WORK/rb-$ARCH.o" \
    -lc++ -framework Accelerate -o "$WORK/app-$ARCH"
done
lipo -create "$WORK/app-arm64" "$WORK/app-x86_64" -output "$APP/Contents/MacOS/LoopKing"

ICONS="$WORK/AppIcon.iconset"
mkdir -p "$ICONS"
for n in 16 32 128 256 512; do
  sips -z $n $n icon.png --out "$ICONS/icon_${n}x${n}.png" >/dev/null
  sips -z $((n*2)) $((n*2)) icon.png --out "$ICONS/icon_${n}x${n}@2x.png" >/dev/null
done
iconutil -c icns "$ICONS" -o "$APP/Contents/Resources/AppIcon.icns"
cp LICENSE "$APP/Contents/Resources/LICENSE.txt"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleExecutable</key><string>LoopKing</string>
<key>CFBundleIdentifier</key><string>local.loopking</string>
<key>CFBundleName</key><string>LoopKing</string>
<key>CFBundleIconFile</key><string>AppIcon</string>
<key>CFBundleShortVersionString</key><string>1.7</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>LSMinimumSystemVersion</key><string>12.0</string>
<key>NSHighResolutionCapable</key><true/>
<key>NSHumanReadableCopyright</key><string>Made by Seyi Ogunjuyigbe
© 2026 Seyi Ogunjuyigbe. GPL v2 or later, no warranty.
Uses the Rubber Band Library.</string>
</dict></plist>
PLIST
codesign --force --sign - "$APP"

# What to hand out: the app and its source, side by side (the GPL asks for both)
rm -rf dist && mkdir dist
ditto -c -k --keepParent "$APP" dist/LoopKing-app.zip
zip -qr dist/LoopKing-source.zip App.swift core.cpp core.h build.sh icon.png README.txt LICENSE third_party docs windows \
  -x 'windows/*/bin/*' 'windows/*/obj/*' 'windows/native/*' 'windows/obj/*' 'windows/dist/*' '*.DS_Store'
rm -rf "$WORK"
echo "Built $PWD/$APP"
echo "Share both files in $PWD/dist"
open "$APP"
