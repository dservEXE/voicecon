#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"

version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' src/Voicecon/Voicecon.csproj)
mkdir -p artifacts
work=$(mktemp -d "$PWD/artifacts/mac.XXXXXXXX")
app="$work/volume/Voicecon.app"
mac="$app/Contents/MacOS"
res="$app/Contents/Resources"
mkdir -p "$mac" "$res"
dotnet publish src/Voicecon.Mac -c Release -r osx-arm64 --self-contained true -p:Version="$version" -o "$mac"
clang -arch arm64 -fobjc-arc -O2 -dynamiclib -mmacosx-version-min=14.0 -install_name @rpath/libVoiceconNative.dylib \
  src/Voicecon.Mac/Native.m -o "$mac/libVoiceconNative.dylib" -framework Security -framework AppKit \
  -framework AVFoundation -framework AudioToolbox -framework CoreGraphics -framework ScreenCaptureKit \
  -framework CoreMedia -framework CoreVideo -framework VideoToolbox -framework CoreImage
cp LICENSE THIRD-PARTY-NOTICES.txt "$res/"
icon="$work/Voicecon.iconset"
mkdir -p "$icon"
for size in 16 32 128 256 512; do
  sips -s format png -z "$size" "$size" src/Voicecon/assets/voicecon.ico --out "$icon/icon_${size}x${size}.png" >/dev/null
  sips -s format png -z "$((size*2))" "$((size*2))" src/Voicecon/assets/voicecon.ico --out "$icon/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$icon" -o "$res/Voicecon.icns"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleName</key><string>Voicecon</string>
<key>CFBundleExecutable</key><string>Voicecon</string>
<key>CFBundleIdentifier</key><string>com.dservexe.voicecon</string>
<key>CFBundleIconFile</key><string>Voicecon.icns</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>$version</string>
<key>CFBundleVersion</key><string>$version</string>
<key>LSMinimumSystemVersion</key><string>14.0</string>
<key>NSHighResolutionCapable</key><true/>
<key>NSMicrophoneUsageDescription</key><string>Микрофон нужен для голосовых звонков Voicecon.</string>
<key>NSScreenCaptureUsageDescription</key><string>Показ основного экрана во время звонка.</string>
</dict></plist>
PLIST
plutil -lint "$app/Contents/Info.plist"
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict --verbose "$app"
ln -s /Applications "$work/volume/Applications"
dmg="$PWD/artifacts/Voicecon-macOS-arm64.dmg"
hdiutil create -ov -fs HFS+ -format UDZO -volname Voicecon -srcfolder "$work/volume" "$dmg"
hdiutil verify "$dmg"
hdiutil attach -nobrowse -readonly -mountpoint "$work/mount" "$dmg"
trap 'hdiutil detach "$work/mount"' EXIT
codesign --verify --deep --strict "$work/mount/Voicecon.app"
bin="$work/mount/Voicecon.app/Contents/MacOS"
for binary in Voicecon libVoiceconNative.dylib libcoreclr.dylib; do
  lipo "$bin/$binary" -verify_arch arm64
done
if [[ "$(uname -m)" == arm64 ]]; then
  "$bin/Voicecon" --self-test
  if [[ "${CI:-}" == true ]]; then "$bin/Voicecon" --ui-test; fi
fi
