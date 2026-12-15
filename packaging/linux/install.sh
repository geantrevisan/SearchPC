#!/bin/sh
# Instala o SearchPC só para o usuário atual (sem sudo):
#   ~/.local/lib/searchpc/SearchPC  + atalho no menu de aplicativos + comando "searchpc"
# Para remover: ./install.sh --uninstall
set -e
HERE="$(cd "$(dirname "$0")" && pwd)"
APP_DIR="$HOME/.local/lib/searchpc"
BIN_DIR="$HOME/.local/bin"
APPS_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
ICON_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps"

if [ "$1" = "--uninstall" ]; then
    pkill -x SearchPC 2>/dev/null || true
    rm -rf "$APP_DIR" "$HOME/.net/SearchPC" "$BIN_DIR/searchpc" "$APPS_DIR/searchpc.desktop" "$ICON_DIR/searchpc.png"
    rm -f "${XDG_CONFIG_HOME:-$HOME/.config}/autostart/searchpc.desktop"
    echo "SearchPC removido. Seus dados (índice e configurações) continuam em ~/.local/share/SearchPC; apague a pasta se quiser."
    exit 0
fi

mkdir -p "$APP_DIR" "$BIN_DIR" "$APPS_DIR" "$ICON_DIR"
pkill -x SearchPC 2>/dev/null || true
install -m 755 "$HERE/SearchPC" "$APP_DIR/SearchPC"
install -m 644 "$HERE/searchpc.png" "$ICON_DIR/searchpc.png"
ln -sf "$APP_DIR/SearchPC" "$BIN_DIR/searchpc"
sed "s|@EXEC@|$APP_DIR/SearchPC|g" "$HERE/searchpc.desktop" > "$APPS_DIR/searchpc.desktop"
chmod 644 "$APPS_DIR/searchpc.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$APPS_DIR" >/dev/null 2>&1 || true
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q "${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor" >/dev/null 2>&1 || true

echo "SearchPC instalado em $APP_DIR"
echo "Abra pelo menu de aplicativos ou rode: searchpc"
case ":$PATH:" in *":$BIN_DIR:"*) ;; *) echo "(adicione $BIN_DIR ao PATH para usar o comando searchpc)";; esac
if [ "${XDG_SESSION_TYPE:-}" = "wayland" ]; then
    echo "Wayland: atalhos globais não são permitidos a apps. Crie um atalho no sistema para: searchpc --spotlight"
fi
