#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
#
# Print the next date-based release version, based on existing git tags.
# Output (suitable for >> "$GITHUB_OUTPUT"):
#   padded=YYYY.MM.DD.N    user-visible: tag vYYYY.MM.DD.N, --version
#   numeric=YYYY.M.D.N     .NET Version and plugin metadata.json
# DATE_OVERRIDE (YYYY-MM-DD) replaces the current UTC date (used by tests).
set -euo pipefail

date_str="${DATE_OVERRIDE:-$(date -u +%F)}"
if ! [[ "$date_str" =~ ^([0-9]{4})-([0-9]{2})-([0-9]{2})$ ]]; then
    echo "error: date must be YYYY-MM-DD, got '$date_str'" >&2
    exit 1
fi
yyyy="${BASH_REMATCH[1]}"
mm="${BASH_REMATCH[2]}"
dd="${BASH_REMATCH[3]}"

max=0
while IFS= read -r tag; do
    n="${tag##*.}"
    if [[ "$n" =~ ^[0-9]+$ ]] && [ "$((10#$n))" -gt "$max" ]; then
        max="$((10#$n))"
    fi
done < <(git tag -l "v${yyyy}.${mm}.${dd}.*")

next="$((max + 1))"
echo "padded=${yyyy}.${mm}.${dd}.${next}"
echo "numeric=${yyyy}.$((10#$mm)).$((10#$dd)).${next}"
