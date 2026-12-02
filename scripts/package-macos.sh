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
mkdir -p "$app/Contents/Resources/app"
cp -R "$publish/." "$app/Contents/Resources/app/"
cat > "$app/Contents/MacOS/OctoDesk" <<'LAUNCHER'
#!/bin/sh
exec "$(dirname "$0")/../Resources/app/OctoDesk.App" "$@"
LAUNCHER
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
<key>CFBundleExecutable</key><string>OctoDesk</string>
<key>CFBundleIconFile</key><string>OctoDesk.icns</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
chmod +x "$app/Contents/MacOS/OctoDesk" "$app/Contents/Resources/app/OctoDesk.App"
plutil -lint "$app/Contents/Info.plist"
# Seal the completed bundle and its native libraries with an ad-hoc signature.
# Developer ID signing and notarization require a distribution certificate.
codesign --force --sign - "$app"
codesign --verify --strict --verbose=2 "$app"
name="OctoDesk-$version-$rid"
ditto -c -k --sequesterRsrc --keepParent "$app" "$output/$name.zip"
mkdir "$work/zip-check"
ditto -x -k "$output/$name.zip" "$work/zip-check"
codesign --verify --strict --verbose=2 "$work/zip-check/OctoDesk.app"
ditto "$app" "$work/dmg/OctoDesk.app"
ln -s /Applications "$work/dmg/Applications"
cat > "$work/dmg/安装说明.txt" <<'TEXT'
安装 OctoDesk

将 OctoDesk.app 拖到此窗口中的 Applications 文件夹，等待复制完成。
然后打开“应用程序”文件夹，双击 OctoDesk 启动。

本应用未经过 Apple 公证。首次打开时，macOS 可能阻止启动。
请打开“系统设置”→“隐私与安全性”，在安全性区域找到 OctoDesk，
点击“仍要打开”，按系统提示确认，然后重新打开应用。
不同 macOS 版本的提示和按钮位置可能有所不同。
TEXT
hdiutil create -volname OctoDesk -srcfolder "$work/dmg" -ov -format UDZO "$output/$name.dmg"
hdiutil verify "$output/$name.dmg"
(cd "$output" && shasum -a 256 "$name.zip" "$name.dmg" > "SHA256SUMS-$rid.txt")
