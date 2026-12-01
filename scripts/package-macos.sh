#!/bin/bash
set -euo pipefail

if [[ $# != 4 ]]; then
  echo "Usage: $0 <publish-directory> <version> <osx-arm64|osx-x64> <output-directory>" >&2
  exit 2
fi
publish=$1
version=$2
rid=$3
output=$4
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
[[ "$rid" == osx-arm64 || "$rid" == osx-x64 ]]
[[ -f "$publish/OctoDesk.App" ]]
root=$(cd "$(dirname "$0")/.." && pwd)
mkdir -p "$output"
output=$(cd "$output" && pwd)
work=$(mktemp -d "${TMPDIR:-/tmp}/octodesk-package.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
app="$work/OctoDesk.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$work/OctoDesk.iconset" "$work/dmg"
cp -R "$publish/." "$app/Contents/MacOS/"
icon="$root/src/OctoDesk.App/Assets/octodesk-icon.png"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$icon" --out "$work/OctoDesk.iconset/icon_${size}x${size}.png" >/dev/null
  double=$((size * 2))
  sips -z "$double" "$double" "$icon" --out "$work/OctoDesk.iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$work/OctoDesk.iconset" -o "$app/Contents/Resources/OctoDesk.icns"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleName</key><string>OctoDesk</string>
<key>CFBundleDisplayName</key><string>OctoDesk</string>
<key>CFBundleIdentifier</key><string>com.withqq.octodesk</string>
<key>CFBundleVersion</key><string>$version</string>
<key>CFBundleShortVersionString</key><string>$version</string>
<key>CFBundleExecutable</key><string>OctoDesk.App</string>
<key>CFBundleIconFile</key><string>OctoDesk.icns</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
chmod +x "$app/Contents/MacOS/OctoDesk.App"
plutil -lint "$app/Contents/Info.plist"
name="OctoDesk-$version-$rid"
ditto -c -k --sequesterRsrc --keepParent "$app" "$output/$name.zip"
ditto "$app" "$work/dmg/OctoDesk.app"
ln -s /Applications "$work/dmg/Applications"
cat > "$work/dmg/安装说明.txt" <<'TEXT'
安装 OctoDesk

将 OctoDesk.app 拖到此窗口中的 Applications 文件夹，等待复制完成。
然后打开“应用程序”文件夹，双击 OctoDesk 启动。
TEXT
hdiutil create -volname OctoDesk -srcfolder "$work/dmg" -ov -format UDZO "$output/$name.dmg"
(cd "$output" && shasum -a 256 "$name.zip" "$name.dmg" > "SHA256SUMS-$rid.txt")
