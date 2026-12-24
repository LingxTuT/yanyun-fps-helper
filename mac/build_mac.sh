#!/bin/bash
# 在 macOS 上编译：需要 Xcode Command Line Tools（swiftc / sips / iconutil / codesign / ditto）
set -euo pipefail
cd "$(dirname "$0")"

APP="燕云帧率延迟小助手"
EXE="YYHelper"
VER="1.0"
BUILD="build"

rm -rf "$BUILD" dist
mkdir -p "$BUILD/$APP.app/Contents/MacOS" "$BUILD/$APP.app/Contents/Resources" dist

echo "== swiftc (universal arm64 + x86_64) =="
FLAGS="-O -framework AppKit -framework WebKit -framework CoreWLAN"
swiftc $FLAGS -target arm64-apple-macos13.0 -o "$BUILD/YYHelper-arm64" src/main.swift
swiftc $FLAGS -target x86_64-apple-macos13.0 -o "$BUILD/YYHelper-x64" src/main.swift
lipo -create "$BUILD/YYHelper-arm64" "$BUILD/YYHelper-x64" -output "$BUILD/$APP.app/Contents/MacOS/$EXE"
lipo -info "$BUILD/$APP.app/Contents/MacOS/$EXE"

cp Info.plist "$BUILD/$APP.app/Contents/Info.plist"
cp assets/index.html "$BUILD/$APP.app/Contents/Resources/index.html"

if [ -f app.png ]; then
  echo "== icon =="
  mkdir -p "$BUILD/AppIcon.iconset"
  for s in 16 32 64 128 256 512; do
    sips -z $s $s app.png --out "$BUILD/AppIcon.iconset/icon_${s}x${s}.png" >/dev/null
    sips -z $((s*2)) $((s*2)) app.png --out "$BUILD/AppIcon.iconset/icon_${s}x${s}@2x.png" >/dev/null
  done
  iconutil -c icns "$BUILD/AppIcon.iconset" -o "$BUILD/$APP.app/Contents/Resources/AppIcon.icns"
fi

echo "== codesign (ad-hoc) =="
codesign --force --deep --sign - "$BUILD/$APP.app"
codesign --verify --deep --strict "$BUILD/$APP.app" && echo "codesign verify ok"

echo "== zip =="
( cd "$BUILD" && ditto -c -k --sequesterRsrc --keepParent "$APP.app" "../dist/${APP}-Mac-v${VER}.zip" )

# 方便用户：把一键安装说明也放进 zip 外面
cat > "dist/使用说明.txt" <<'TXT'
燕云帧率延迟小助手（macOS 版）安装：
1) 解压 zip 得到「燕云帧率延迟小助手.app」
2) 拖进「应用程序」
3) 第一次打开：在「应用程序」右键 → 打开 → 打开
   若被拦：系统设置 → 隐私与安全性 → 往下拉 → 点「仍要打开」
   （未做苹果开发者公证，首次需要手动放行一次）
更省事：直接用 Release 页给的一键终端命令（自动下载 + 解除隔离 + 装好 + 打开）
TXT
ls -la dist
