#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
#
# Tests for next-version.sh using a throwaway git repository.
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SUT="$SCRIPT_DIR/next-version.sh"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
cd "$TMP"
git init -q .
git config user.email test@example.invalid
git config user.name test
git commit -q --allow-empty -m init

fail=0
check() {
    local desc="$1" expected="$2" actual
    actual="$(DATE_OVERRIDE=2026-12-05 "$SUT")"
    if [ "$actual" = "$expected" ]; then
        echo "ok   - $desc"
    else
        echo "FAIL - $desc"
        echo "  expected: $expected"
        echo "  actual:   $actual"
        fail=1
    fi
}

check "first release of the day" $'padded=2026.12.05.1\nnumeric=2026.12.5.1'

git tag v2026.12.05.1
git tag v2026.12.05.2
git tag v2026.12.04.9
check "increments past the highest tag; other days ignored" $'padded=2026.12.05.3\nnumeric=2026.12.5.3'

git tag v2026.12.05.10
check "compares numerically, not lexically" $'padded=2026.12.05.11\nnumeric=2026.12.5.11'

exit "$fail"
