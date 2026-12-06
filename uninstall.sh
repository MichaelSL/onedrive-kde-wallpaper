#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
#
# Remove the OneDrive Photos wallpaper service and Plasma plugin.
# Usage: uninstall.sh [--purge]
#   --purge  also sign out and delete config, data and cache directories.
#
# Set ONEDRIVE_WALLPAPER_DRY_RUN=1 to print mutating commands without running.
set -euo pipefail

PLUGIN_ID="io.github.michaelsl.onedrivephotos"
UNIT="onedrive-wallpaper"

die() { echo "error: $*" >&2; exit 1; }

DRY_RUN="${ONEDRIVE_WALLPAPER_DRY_RUN:-0}"

run() {
    if [ "$DRY_RUN" = "1" ]; then
        printf '[dry-run]'
        printf ' %q' "$@"
        printf '\n'
    else
        "$@"
    fi
}

PURGE=0
for arg in "$@"; do
    case "$arg" in
        --purge) PURGE=1 ;;
        -h|--help) echo "Usage: $0 [--purge]"; exit 0 ;;
        *) die "unknown argument: $arg (usage: $0 [--purge])" ;;
    esac
done

if [ "$(id -u)" -eq 0 ]; then
    die "do not run as root; this removes files from your user account"
fi

LIB_DIR="$HOME/.local/lib/onedrive-wallpaper"
BIN_LINK="$HOME/.local/bin/onedrive-wallpaper"
UNIT_DIR="$HOME/.config/systemd/user"

if [ "$PURGE" = 1 ]; then
    # Sign out first, while the binary still exists.
    if [ -x "$LIB_DIR/onedrive-wallpaper" ]; then
        run "$LIB_DIR/onedrive-wallpaper" logout || echo "warning: logout failed; continuing" >&2
    fi
fi

if command -v systemctl >/dev/null 2>&1; then
    run systemctl --user disable --now "$UNIT" 2>/dev/null || true
fi

run rm -f "$UNIT_DIR/$UNIT.service"
run rm -rf "$UNIT_DIR/$UNIT.service.d"
run rm -f "$BIN_LINK"
run rm -rf "$LIB_DIR" "$LIB_DIR.new" # .new: staging left by a failed install

if command -v systemctl >/dev/null 2>&1; then
    run systemctl --user daemon-reload || true
fi

if command -v kpackagetool6 >/dev/null 2>&1; then
    run kpackagetool6 -t Plasma/Wallpaper -r "$PLUGIN_ID" || echo "note: plugin $PLUGIN_ID was not installed" >&2
else
    echo "warning: kpackagetool6 not found; plugin $PLUGIN_ID not removed" >&2
fi

if [ "$PURGE" = 1 ]; then
    run rm -rf "${XDG_CONFIG_HOME:-$HOME/.config}/onedrive-wallpaper"
    run rm -rf "${XDG_DATA_HOME:-$HOME/.local/share}/onedrive-wallpaper"
    run rm -rf "${XDG_CACHE_HOME:-$HOME/.cache}/onedrive-wallpaper"
fi

echo "Uninstalled."
