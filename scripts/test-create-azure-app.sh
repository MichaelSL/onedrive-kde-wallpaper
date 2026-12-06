#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
#
# Tests for create-azure-app.sh. A stub `az` placed first on PATH records every call and returns
# canned answers, so no real Azure CLI session or app registration is touched.
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SUT="$SCRIPT_DIR/create-azure-app.sh"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

GRAPH=00000003-0000-0000-c000-000000000000
FILES_READ_ID=10465720-29dd-4523-a11a-6a75c743c9d9
OFFLINE_ID=7427e0e9-2fba-42fe-b0c0-848c9e6a8182
NEW_APP_ID=11111111-2222-3333-4444-555555555555
OLD_APP_ID=99999999-8888-7777-6666-555555555555
REDIRECT=https://login.microsoftonline.com/common/oauth2/nativeclient

mkdir -p "$TMP/bin"
cat > "$TMP/bin/az" <<EOF
#!/usr/bin/env bash
printf '%s\n' "\$*" >> "\$AZ_LOG"
[ "\${STUB_FAIL_IF_CALLED:-0}" = 1 ] && { echo "stub az: unexpected call" >&2; exit 99; }
case "\$*" in
    "account show"*) [ "\${STUB_LOGGED_OUT:-0}" = 1 ] && exit 1; echo '{}' ;;
    "ad app list"*) [ -n "\${STUB_APPS:-}" ] && printf '%s\n' "\$STUB_APPS" ;;
    "ad app create"*) echo "$NEW_APP_ID" ;;
    "ad app update"*) ;;
    "ad sp show"*"'Files.Read'"*) echo "$FILES_READ_ID" ;;
    "ad sp show"*"'offline_access'"*) echo "$OFFLINE_ID" ;;
    "ad app show"*) [ -n "\${STUB_PERMS:-}" ] && printf '%s\n' "\$STUB_PERMS" ;;
    "ad app permission add"*) ;;
    "ad app delete"*) ;;
    *) echo "stub az: unknown command: \$*" >&2; exit 98 ;;
esac
exit 0
EOF
chmod +x "$TMP/bin/az"

fail=0
pass() { echo "ok   - $1"; }
failed() {
    echo "FAIL - $1"
    shift
    printf '  %s\n' "$@"
    fail=1
}

# Runs the script with a fresh call log and config dir. Sets $out, $status and $calls.
run() {
    : > "$TMP/az.log"
    status=0
    out="$(PATH="$TMP/bin:$PATH" AZ_LOG="$TMP/az.log" XDG_CONFIG_HOME="$TMP/config" "$SUT" "$@" 2>&1)" || status=$?
    calls="$(cat "$TMP/az.log")"
}

expect_contains() {
    local desc="$1" haystack="$2" needle="$3"
    if [[ "$haystack" == *"$needle"* ]]; then pass "$desc"; else failed "$desc" "missing: $needle" "in: $haystack"; fi
}

expect_not_contains() {
    local desc="$1" haystack="$2" needle="$3"
    if [[ "$haystack" != *"$needle"* ]]; then pass "$desc"; else failed "$desc" "unexpected: $needle" "in: $haystack"; fi
}

expect_eq() {
    local desc="$1" expected="$2" actual="$3"
    if [ "$expected" = "$actual" ]; then pass "$desc"; else failed "$desc" "expected: $expected" "actual:   $actual"; fi
}

# --- dry run -------------------------------------------------------------------------------------
STUB_FAIL_IF_CALLED=1 STUB_LOGGED_OUT=1 run --dry-run --name "Test App"
expect_eq "dry run succeeds without being logged in" 0 "$status"
expect_eq "dry run makes no az calls" "" "$calls"
expect_contains "dry run shows the lookup" "$out" \
    "az ad app list --display-name 'Test App' --query \"[?displayName=='Test App'].appId\" --output tsv"
expect_contains "dry run shows the create" "$out" \
    "az ad app create --display-name 'Test App' --sign-in-audience PersonalMicrosoftAccount --requested-access-token-version 2 --is-fallback-public-client true --public-client-redirect-uris $REDIRECT --query appId --output tsv"
expect_contains "dry run shows the scope lookup" "$out" \
    "az ad sp show --id $GRAPH --query \"oauth2PermissionScopes[?value=='Files.Read'].id | [0]\" --output tsv"
expect_contains "dry run shows the permission add with placeholders" "$out" \
    "az ad app permission add --id '<app-id>' --api $GRAPH --api-permissions '<Files.Read-id>=Scope' '<offline_access-id>=Scope' --only-show-errors"

STUB_FAIL_IF_CALLED=1 run --dry-run --delete --name "Test App"
expect_eq "dry-run delete succeeds" 0 "$status"
expect_eq "dry-run delete makes no az calls" "" "$calls"
expect_contains "dry-run delete shows the delete" "$out" "az ad app delete --id '<app-id>'"

# --- default name ----------------------------------------------------------------------------------
STUB_FAIL_IF_CALLED=1 run --dry-run
expect_contains "default display name includes the host name" "$out" "'OneDrive Photos Wallpaper ($(uname -n))'"

# --- not logged in ---------------------------------------------------------------------------------
STUB_LOGGED_OUT=1 run --name "Test App"
expect_eq "not logged in exits 1" 1 "$status"
expect_contains "not logged in explains az login" "$out" "az login --allow-no-subscriptions"
expect_contains "not logged in explains the tenant" "$out" "tenant"
expect_not_contains "not logged in creates nothing" "$calls" "ad app create"

# --- create path -----------------------------------------------------------------------------------
run --name "Test App"
expect_eq "create succeeds" 0 "$status"
expected_calls="account show --output none
ad app list --display-name Test App --query [?displayName=='Test App'].appId --output tsv
ad app create --display-name Test App --sign-in-audience PersonalMicrosoftAccount --requested-access-token-version 2 --is-fallback-public-client true --public-client-redirect-uris $REDIRECT --query appId --output tsv
ad sp show --id $GRAPH --query oauth2PermissionScopes[?value=='Files.Read'].id | [0] --output tsv
ad sp show --id $GRAPH --query oauth2PermissionScopes[?value=='offline_access'].id | [0] --output tsv
ad app show --id $NEW_APP_ID --query requiredResourceAccess[?resourceAppId=='$GRAPH'].resourceAccess[].id --output tsv
ad app permission add --id $NEW_APP_ID --api $GRAPH --api-permissions $FILES_READ_ID=Scope $OFFLINE_ID=Scope --only-show-errors"
expect_eq "create issues the az calls in order" "$expected_calls" "$calls"
expect_contains "create prints the client ID" "$out" "$NEW_APP_ID"
if [ ! -e "$TMP/config" ]; then
    pass "create without --write-config leaves config alone"
else
    failed "create without --write-config leaves config alone" "config dir was created"
fi

# --- reuse path ------------------------------------------------------------------------------------
STUB_APPS="$OLD_APP_ID" STUB_PERMS="$FILES_READ_ID" run --name "Test App"
expect_eq "reuse succeeds" 0 "$status"
expect_not_contains "reuse does not create" "$calls" "ad app create"
expect_contains "reuse sets the token version first" "$calls" \
    "ad app update --id $OLD_APP_ID --requested-access-token-version 2"
expect_contains "reuse updates the settings" "$calls" \
    "ad app update --id $OLD_APP_ID --sign-in-audience PersonalMicrosoftAccount --is-fallback-public-client true --public-client-redirect-uris $REDIRECT"
expect_contains "reuse adds only the missing permission" "$calls" \
    "ad app permission add --id $OLD_APP_ID --api $GRAPH --api-permissions $OFFLINE_ID=Scope --only-show-errors"
expect_not_contains "reuse does not re-add an existing permission" "$calls" "$FILES_READ_ID=Scope"
expect_contains "reuse prints the client ID" "$out" "$OLD_APP_ID"

STUB_APPS="$OLD_APP_ID" STUB_PERMS="$FILES_READ_ID"$'\n'"$OFFLINE_ID" run --name "Test App"
expect_eq "reuse with all permissions succeeds" 0 "$status"
expect_not_contains "reuse with all permissions adds none" "$calls" "permission add"

STUB_APPS="$OLD_APP_ID"$'\n'"$NEW_APP_ID" run --name "Test App"
expect_eq "several matching apps is an error" 1 "$status"
expect_contains "several matching apps are listed" "$out" "$OLD_APP_ID"
expect_contains "several matching apps are listed (2)" "$out" "$NEW_APP_ID"
expect_not_contains "several matching apps: nothing changed" "$calls" "ad app update"

# --- write config ----------------------------------------------------------------------------------
check_write_config() {
    local label="$1"
    rm -rf "$TMP/config"
    mkdir -p "$TMP/config/onedrive-wallpaper"
    printf '{\n  "rootPath": "Pictures/Camera Roll",\n  "port": 1234,\n  "clientId": "old"\n}\n' \
        > "$TMP/config/onedrive-wallpaper/config.json"
    chmod 644 "$TMP/config/onedrive-wallpaper/config.json"
    run --name "Test App" --write-config
    expect_eq "$label: succeeds" 0 "$status"
    local file="$TMP/config/onedrive-wallpaper/config.json"
    expect_eq "$label: merged keys" "Pictures/Camera Roll|1234|$NEW_APP_ID" \
        "$(python3 -I -c 'import json,sys; d=json.load(open(sys.argv[1])); print(d["rootPath"], d["port"], d["clientId"], sep="|")' "$file")"
    expect_eq "$label: file mode 600" 600 "$(stat -c %a "$file")"
}
# Content that is not a single JSON object must fail and leave the file as it was.
check_rejects() {
    local label="$1" content="$2"
    printf '%s' "$content" > "$TMP/config/onedrive-wallpaper/config.json"
    run --name "Test App" --write-config
    expect_eq "$label: fails" 1 "$status"
    expect_eq "$label: left unchanged" "$content" "$(cat "$TMP/config/onedrive-wallpaper/config.json")"
}

for tool in jq python3; do
    if ! command -v "$tool" > /dev/null; then
        echo "skip - write-config ($tool): not installed"
        continue
    fi
    export CREATE_AZURE_APP_JSON_TOOL="$tool"
    check_write_config "write-config ($tool)"

    : > "$TMP/config/onedrive-wallpaper/config.json"
    run --name "Test App" --write-config
    expect_eq "write-config ($tool) empty file: succeeds" 0 "$status"
    expect_contains "write-config ($tool) empty file: notes it" "$out" "is empty; treating it as {}"
    expect_eq "write-config ($tool) empty file: content" "$NEW_APP_ID" \
        "$(python3 -I -c 'import json,sys; d=json.load(open(sys.argv[1])); print(d["clientId"] if list(d) == ["clientId"] else d)' "$TMP/config/onedrive-wallpaper/config.json")"

    check_rejects "write-config ($tool) null" "null"
    check_rejects "write-config ($tool) array" '[{"a": 1}]'
    check_rejects "write-config ($tool) two objects" '{"a": 1} {"b": 2}'
    check_rejects "write-config ($tool) invalid JSON" "not json"
    unset CREATE_AZURE_APP_JSON_TOOL
done

rm -rf "$TMP/config"
run --name "Test App" --write-config
expect_eq "write-config new file: succeeds" 0 "$status"
expect_eq "write-config new file: dir mode 700" 700 "$(stat -c %a "$TMP/config/onedrive-wallpaper")"
expect_eq "write-config new file: file mode 600" 600 "$(stat -c %a "$TMP/config/onedrive-wallpaper/config.json")"
expect_eq "write-config new file: content" "$NEW_APP_ID" \
    "$(python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1]))["clientId"])' "$TMP/config/onedrive-wallpaper/config.json")"


# --- delete ----------------------------------------------------------------------------------------
STUB_APPS="$OLD_APP_ID" run --delete --yes --name "Test App"
expect_eq "delete --yes succeeds" 0 "$status"
expect_contains "delete --yes deletes" "$calls" "ad app delete --id $OLD_APP_ID"

: > "$TMP/az.log"
status=0
out="$(echo n | PATH="$TMP/bin:$PATH" AZ_LOG="$TMP/az.log" STUB_APPS="$OLD_APP_ID" "$SUT" --delete --name "Test App" 2>&1)" \
    || status=$?
expect_eq "delete declined exits 1" 1 "$status"
expect_not_contains "delete declined does not delete" "$(cat "$TMP/az.log")" "ad app delete"

: > "$TMP/az.log"
out="$(echo y | PATH="$TMP/bin:$PATH" AZ_LOG="$TMP/az.log" STUB_APPS="$OLD_APP_ID" "$SUT" --delete --name "Test App" 2>&1)"
expect_contains "delete confirmed deletes" "$(cat "$TMP/az.log")" "ad app delete --id $OLD_APP_ID"

run --delete --yes --name "Test App"
expect_eq "delete with no app succeeds" 0 "$status"
expect_not_contains "delete with no app deletes nothing" "$calls" "ad app delete"

# --- usage -----------------------------------------------------------------------------------------
run --bogus
expect_eq "unknown option exits 2" 2 "$status"
run --name "it's"
expect_eq "name with a quote is rejected" 2 "$status"
run --help
expect_eq "help exits 0" 0 "$status"
expect_contains "help lists --write-config" "$out" "--write-config"

exit "$fail"
