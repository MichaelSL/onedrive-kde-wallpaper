#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
#
# Install the OneDrive Photos wallpaper service and Plasma plugin for the
# current user. Works from a release archive (bin/onedrive-wallpaper next to
# this script) or from a source checkout (src/OneDriveWallpaper).
#
# Set ONEDRIVE_WALLPAPER_DRY_RUN=1 to print mutating commands without running.
set -euo pipefail

usage() {
    cat <<'USAGE'
Usage: ./install.sh [-h|--help]

Installs the OneDrive Photos wallpaper for the current user (never as root):
  - the service into ~/.local/lib/onedrive-wallpaper, linked from ~/.local/bin
  - the systemd user unit "onedrive-wallpaper" (enabled and started)
  - the Plasma plugin, via kpackagetool6

Modes (detected automatically):
  release  bin/onedrive-wallpaper sits next to this script (release archive)
  source   src/OneDriveWallpaper sits next to this script (needs the .NET 11 SDK)

Environment:
  ONEDRIVE_WALLPAPER_DRY_RUN=1  print the mutating commands without running them

The installer takes no other arguments.
USAGE
}

case "$#:${1:-}" in
    0:) ;;
    1:-h | 1:--help) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
esac

PLUGIN_ID="io.github.michaelsl.onedrivephotos"
UNIT="onedrive-wallpaper"

die() { echo "error: $*" >&2; exit 1; }

DRY_RUN="${ONEDRIVE_WALLPAPER_DRY_RUN:-0}"

# Run a mutating command, or only print it in dry-run mode.
run() {
    if [ "$DRY_RUN" = "1" ]; then
        printf '[dry-run]'
        printf ' %q' "$@"
        printf '\n'
    else
        "$@"
    fi
}

if [ "$(id -u)" -eq 0 ]; then
    die "do not run as root; this installs into your user account"
fi

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

LIB_DIR="$HOME/.local/lib/onedrive-wallpaper"
BIN_DIR="$HOME/.local/bin"
UNIT_DIR="$HOME/.config/systemd/user"
DROPIN_DIR="$UNIT_DIR/$UNIT.service.d"

command -v kpackagetool6 >/dev/null 2>&1 || die "kpackagetool6 not found (install KDE Plasma 6 / kpackage)"
command -v systemctl >/dev/null 2>&1 || die "systemctl not found (a systemd user session is required)"

if [ -f "$SCRIPT_DIR/bin/onedrive-wallpaper" ]; then
    MODE=release
elif [ -d "$SCRIPT_DIR/src/OneDriveWallpaper" ]; then
    MODE=source
    command -v dotnet >/dev/null 2>&1 || die "dotnet not found (the .NET 11 SDK is required to install from source)"
else
    die "cannot find bin/onedrive-wallpaper or src/OneDriveWallpaper next to $SCRIPT_DIR/install.sh"
fi
[ -f "$SCRIPT_DIR/packaging/$UNIT.service" ] || die "missing $SCRIPT_DIR/packaging/$UNIT.service"
[ -d "$SCRIPT_DIR/plugin" ] || die "missing $SCRIPT_DIR/plugin"

echo "Installing in $MODE mode"

# Build into a fresh staging directory, then swap it in: files dropped by a newer version never linger, and a
# failed build or copy (set -e stops the script) leaves the previous install intact.
case "$LIB_DIR" in
    */onedrive-wallpaper) ;;
    *) die "refusing to clear unexpected library directory '$LIB_DIR'" ;;
esac
[ -n "${LIB_DIR%/onedrive-wallpaper}" ] || die "refusing to clear '$LIB_DIR'"
NEW_LIB_DIR="$LIB_DIR.new"
run rm -rf "$NEW_LIB_DIR"
run mkdir -p "$NEW_LIB_DIR" "$BIN_DIR" "$UNIT_DIR"

if [ "$MODE" = release ]; then
    run cp -a "$SCRIPT_DIR/bin/." "$NEW_LIB_DIR/"
else
    run dotnet publish "$SCRIPT_DIR/src/OneDriveWallpaper" -c Release -o "$NEW_LIB_DIR"
fi

run rm -rf "$LIB_DIR"
run mv "$NEW_LIB_DIR" "$LIB_DIR"

if [ "$MODE" = release ]; then
    # Self-contained build: no DOTNET_ROOT needed; drop any stale drop-in.
    run rm -rf "$DROPIN_DIR"
else
    dotnet_real="$(readlink -f "$(command -v dotnet)")"
    dotnet_root="$(dirname "$dotnet_real")"
    run mkdir -p "$DROPIN_DIR"
    if [ "$DRY_RUN" = "1" ]; then
        echo "[dry-run] write $DROPIN_DIR/dotnet.conf:"
        printf '[Service]\nEnvironment=DOTNET_ROOT=%s\n' "$dotnet_root" | sed 's/^/[dry-run]   /'
    else
        printf '[Service]\nEnvironment=DOTNET_ROOT=%s\n' "$dotnet_root" > "$DROPIN_DIR/dotnet.conf"
    fi
fi

run ln -sfn "$LIB_DIR/onedrive-wallpaper" "$BIN_DIR/onedrive-wallpaper"
run install -m 0644 "$SCRIPT_DIR/packaging/$UNIT.service" "$UNIT_DIR/$UNIT.service"

run systemctl --user daemon-reload
if [ "$DRY_RUN" != "1" ] && systemctl --user is-active --quiet "$UNIT"; then
    run systemctl --user enable "$UNIT"
    run systemctl --user restart "$UNIT"
else
    run systemctl --user enable --now "$UNIT"
fi

if [ "$DRY_RUN" = "1" ]; then
    run kpackagetool6 -t Plasma/Wallpaper -u "$SCRIPT_DIR/plugin"
    echo "[dry-run] (falls back to -i if the upgrade fails)"
else
    kpackagetool6 -t Plasma/Wallpaper -u "$SCRIPT_DIR/plugin" \
        || kpackagetool6 -t Plasma/Wallpaper -i "$SCRIPT_DIR/plugin"
fi

case ":$PATH:" in
    *":$BIN_DIR:"*) ;;
    *) echo "warning: $BIN_DIR is not on your PATH; add it to run 'onedrive-wallpaper' directly" >&2 ;;
esac

cat <<MSG

Installed. Next steps:
  1. Register an Azure app (once): scripts/create-azure-app.sh --write-config
     (see the README, "Azure app registration")
  2. Run: onedrive-wallpaper login
  3. Open Desktop and Wallpaper settings and pick "OneDrive Photos"
     (plugin id: $PLUGIN_ID).
MSG
