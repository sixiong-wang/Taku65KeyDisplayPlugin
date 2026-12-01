#!/bin/bash
# 构建 Taku65KeyDisplayPlugin.app（macOS 11 及以上，同时支持 Apple 芯片和 Intel）
# 用法：在终端里进入本文件夹，运行  ./build.sh
set -euo pipefail
cd "$(dirname "$0")"

APP_NAME="Taku65KeyDisplayPlugin"
APP="$APP_NAME.app"
BUNDLE_ID="com.taku65.keydisplayplugin"
SRC="$APP_NAME.swift"
MIN_OS="11.0"

echo "============================================"
echo "  $APP_NAME build (macOS)"
echo "  Folder: $(pwd)"
echo "============================================"

# icons 文件夹：发布包里在本文件夹，GitHub 仓库里在上一级目录
ICONS="icons"
[ -d "$ICONS" ] || ICONS="../icons"

if [ ! -f "$SRC" ] || [ ! -d "$ICONS" ]; then
  echo "[ERROR] 找不到 $SRC 或 icons 文件夹。请先完整解压 zip，再在解压后的文件夹里运行 ./build.sh"
  exit 1
fi

if ! command -v swiftc >/dev/null 2>&1; then
  echo "[ERROR] 没有找到 Swift 编译器。请先在终端运行： xcode-select --install"
  echo "        安装 Xcode Command Line Tools 后再运行 ./build.sh"
  exit 1
fi

# 如果程序正在运行，先退出它
if pgrep -x "$APP_NAME" >/dev/null 2>&1; then
  echo "$APP_NAME 正在运行，先关闭它 ..."
  pkill -x "$APP_NAME" || true
  sleep 1
fi

rm -rf build "$APP"
mkdir -p build

echo "编译 Apple 芯片版本 ..."
if ! swiftc -O -swift-version 5 -target "arm64-apple-macos$MIN_OS" -o build/arm64 "$SRC" 2> build/build.log; then
  cat build/build.log
  echo
  echo "[ERROR] 编译失败。完整输出保存在 build/build.log，请把它发给开发者。"
  exit 1
fi

ARCHS="build/arm64"
echo "编译 Intel 版本 ..."
if swiftc -O -swift-version 5 -target "x86_64-apple-macos$MIN_OS" -o build/x86_64 "$SRC" 2>>build/build.log; then
  ARCHS="build/arm64 build/x86_64"
else
  echo "（Intel 版本编译失败，只生成 Apple 芯片版本，详见 build/build.log）"
fi
lipo -create -output build/$APP_NAME $ARCHS

echo "打包 $APP ..."
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp build/$APP_NAME "$APP/Contents/MacOS/$APP_NAME"
cp -R "$ICONS" "$APP/Contents/Resources/icons"

# 用 logo.png 生成应用图标
ICONSET=build/AppIcon.iconset
mkdir -p "$ICONSET"
for s in 16 32 128 256 512; do
  sips -z $s $s "$ICONS/logo.png" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
  d=$((s * 2))
  sips -z $d $d "$ICONS/logo.png" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns" || echo "（应用图标生成失败，不影响使用）"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>$APP_NAME</string>
  <key>CFBundleDisplayName</key><string>$APP_NAME</string>
  <key>CFBundleIdentifier</key><string>$BUNDLE_ID</string>
  <key>CFBundleExecutable</key><string>$APP_NAME</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.1.0</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>LSMinimumSystemVersion</key><string>$MIN_OS</string>
  <key>LSUIElement</key><true/>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST

# 清除从网上下载带来的隔离属性，再做本地签名，让「辅助功能」权限能正确对应到这个应用
xattr -cr "$APP" 2>/dev/null || true
codesign --force --deep --sign - "$APP"

echo
echo "[OK] 构建完成：$(pwd)/$APP"
echo "     建议把它拖到「应用程序」文件夹，然后双击打开。"
echo "     第一次运行时，请在「系统设置 → 隐私与安全性 → 辅助功能」中允许 $APP_NAME。"
