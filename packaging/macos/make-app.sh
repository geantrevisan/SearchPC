#!/bin/sh
# Monta SearchPC.app a partir de um "dotnet publish" para osx-x64/osx-arm64 e compacta em ZIP.
# Uso: make-app.sh <pasta-publish> <versao> <arquivo.zip>
# Rodar no macOS (usa sips/iconutil para o ícone e ditto para o ZIP).
set -e
PUB="$1"; VERSION="$2"; OUT="$3"
HERE="$(cd "$(dirname "$0")" && pwd)"
WORK="$(mktemp -d)"
APP="$WORK/SearchPC.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$PUB"/. "$APP/Contents/MacOS/"
chmod +x "$APP/Contents/MacOS/SearchPC"
sed "s|@VERSION@|$VERSION|g" "$HERE/Info.plist" > "$APP/Contents/Info.plist"

ICONSET="$WORK/SearchPC.iconset"
mkdir -p "$ICONSET"
SRC="$HERE/../linux/searchpc.png"
for s in 16 32 128 256; do
    sips -z $s $s "$SRC" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
    d=$((s * 2)); [ $d -le 256 ] && sips -z $d $d "$SRC" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/SearchPC.icns"

# assinatura ad-hoc: sem ela o Gatekeeper recusa binários arm64
codesign --force --deep --sign - "$APP" >/dev/null 2>&1 || true
mkdir -p "$(dirname "$OUT")"
ditto -c -k --sequesterRsrc --keepParent "$APP" "$OUT"
rm -rf "$WORK"
echo "Gerado $OUT"
