#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
#
# Tests for install.sh argument handling: --help and unknown arguments must have no side effects.
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SUT="$SCRIPT_DIR/../install.sh"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
mkdir -p "$TMP/home" "$TMP/bin"
CALLS="$TMP/calls"
: > "$CALLS"
# Any call to these tools is a side effect (or at least a sign install.sh went past argument parsing).
for tool in systemctl kpackagetool6 dotnet; do
    printf '#!/bin/sh\necho "%s $*" >> "%s"\nexit 99\n' "$tool" "$CALLS" > "$TMP/bin/$tool"
    chmod +x "$TMP/bin/$tool"
done

fail=0
run_sut() {
    HOME="$TMP/home" PATH="$TMP/bin:$PATH" ONEDRIVE_WALLPAPER_DRY_RUN=1 "$SUT" "$@" > "$TMP/out" 2> "$TMP/err"
}

check() {
    local desc="$1" ok="$2"
    if [ "$ok" = 1 ]; then
        echo "ok   - $desc"
    else
        echo "FAIL - $desc"
        fail=1
    fi
}

no_side_effects() {
    [ ! -s "$CALLS" ] && [ -z "$(find "$TMP/home" -mindepth 1 -print -quit)" ] && ! grep -q 'dry-run\|Installing' "$TMP/out" "$TMP/err"
}

for flag in --help -h; do
    code=0
    run_sut "$flag" || code=$?
    check "$flag exits 0" "$([ "$code" -eq 0 ] && echo 1 || echo 0)"
    check "$flag prints usage mentioning dry-run" "$(grep -q 'Usage: ./install.sh' "$TMP/out" && grep -q ONEDRIVE_WALLPAPER_DRY_RUN "$TMP/out" && echo 1 || echo 0)"
    check "$flag has no side effects" "$(no_side_effects && echo 1 || echo 0)"
done

for args in "--bogus" "--help extra"; do
    code=0
    # shellcheck disable=SC2086 # intentional word splitting of the test arguments
    run_sut $args || code=$?
    check "'$args' exits 2" "$([ "$code" -eq 2 ] && echo 1 || echo 0)"
    check "'$args' prints usage to stderr only" "$(grep -q 'Usage:' "$TMP/err" && [ ! -s "$TMP/out" ] && echo 1 || echo 0)"
    check "'$args' has no side effects" "$(no_side_effects && echo 1 || echo 0)"
done

exit "$fail"
