#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-or-later
#
# Creates (or updates) the Microsoft Entra app registration that onedrive-wallpaper signs in with:
# personal Microsoft accounts only, public client (device-code flow), delegated Microsoft Graph
# permissions Files.Read and offline_access. No secret is created. Uses the Azure CLI.
set -euo pipefail

GRAPH_APP_ID=00000003-0000-0000-c000-000000000000
REDIRECT_URI=https://login.microsoftonline.com/common/oauth2/nativeclient
SCOPES=(Files.Read offline_access)

usage() {
    cat <<EOF
Usage: $(basename -- "$0") [options]

Creates the Azure app registration for onedrive-wallpaper in the Microsoft Entra tenant you are
signed in to with the Azure CLI, and prints its Application (client) ID. Running it again reuses
the registration with the same display name and brings its settings up to date; its public-client
(mobile & desktop) redirect URIs are replaced by the native-client URI.

Options:
  --name NAME      Display name (default: "OneDrive Photos Wallpaper (<hostname>)")
  --write-config   Store the client ID as "clientId" in
                   \${XDG_CONFIG_HOME:-~/.config}/onedrive-wallpaper/config.json, keeping other keys
  --dry-run        Print the az commands instead of running them (needs no sign-in)
  --delete         Delete the registration with this display name (asks first)
  --yes            With --delete: do not ask
  -h, --help       Show this help
EOF
}

die() { echo "error: $*" >&2; exit 1; }
usage_error() { echo "error: $*" >&2; echo "Run with --help for usage." >&2; exit 2; }

name="OneDrive Photos Wallpaper ($(uname -n))"
write_config=0
dry_run=0
delete=0
yes=0
while [ $# -gt 0 ]; do
    case "$1" in
        --name)
            [ $# -ge 2 ] || usage_error "--name needs a value"
            name="$2"
            shift 2
            ;;
        --write-config) write_config=1; shift ;;
        --dry-run) dry_run=1; shift ;;
        --delete) delete=1; shift ;;
        --yes) yes=1; shift ;;
        -h | --help) usage; exit 0 ;;
        *) usage_error "unknown option: $1" ;;
    esac
done
[ -n "$name" ] || usage_error "--name must not be empty"
# The name goes into JMESPath string literals ('...'), which cannot hold a single quote here.
[[ "$name" != *"'"* ]] || usage_error "--name must not contain a single quote"
[ "$delete" = 0 ] || [ "$write_config" = 0 ] || usage_error "--delete and --write-config cannot be combined"

# Quotes one argument for display so the printed command can be pasted into a shell.
shell_quote() {
    local arg="$1"
    if [[ "$arg" =~ ^[A-Za-z0-9_./:=@,+%-]+$ ]]; then
        printf '%s' "$arg"
    elif [[ "$arg" != *"'"* ]]; then
        printf "'%s'" "$arg"
    elif [[ "$arg" != *[\"\$\`\\!]* ]]; then
        printf '"%s"' "$arg"
    else
        printf '%q' "$arg"
    fi
}

show() {
    local out="+ az" arg
    for arg in "$@"; do out+=" $(shell_quote "$arg")"; done
    echo "$out"
}

# Runs az, or with --dry-run only prints the command.
az_run() {
    if [ "$dry_run" = 1 ]; then
        show "$@"
    else
        az "$@"
    fi
}

# Prints the appIds of registrations whose display name is exactly $name, one per line.
# (`az ad app list --display-name` matches by prefix, so the query filters for an exact match.)
find_apps() {
    az_run ad app list --display-name "$name" --query "[?displayName=='$name'].appId" --output tsv
}

check_login() {
    command -v az > /dev/null || die "the Azure CLI (az) is not installed: https://learn.microsoft.com/cli/azure/install-azure-cli"
    if ! az account show --output none 2> /dev/null; then
        cat >&2 <<'EOF'
error: the Azure CLI is not signed in. Sign in first:

    az login --allow-no-subscriptions

An app registration lives in a Microsoft Entra tenant (directory). A personal Microsoft account
(outlook.com, hotmail.com, live.com) does not come with one: if `az login` finds no tenant, create
a free Azure account at https://azure.microsoft.com/free/ with that account. Sign-up creates a
tenant with you as its Global Administrator. Then sign in as above; --allow-no-subscriptions lets
you sign in to a tenant that has no Azure subscription. The registration lives in that tenant but
signs in personal Microsoft accounts only.
EOF
        exit 1
    fi
}

confirm() {
    local answer
    printf '%s [y/N] ' "$1"
    read -r answer || answer=""
    [[ "$answer" == [yY] || "$answer" == [yY][eE][sS] ]]
}

# Merges "clientId": $1 into the config file, keeping other keys; dir 0700, file 0600.
write_client_id() {
    local app_id="$1"
    local dir="${XDG_CONFIG_HOME:-$HOME/.config}/onedrive-wallpaper"
    local file="$dir/config.json"
    if [ ! -d "$dir" ]; then
        mkdir -p "$(dirname -- "$dir")"
        mkdir -m 700 "$dir"
    else
        chmod 700 "$dir" 2> /dev/null || true
    fi
    # Both back-ends accept: no file, or an empty/whitespace-only file (both treated as {}), or a
    # file holding exactly one JSON object. Anything else (invalid JSON, null, an array, several
    # documents) is an error and the file is left untouched.
    local tool="${CREATE_AZURE_APP_JSON_TOOL:-}"
    if [ -z "$tool" ]; then
        if command -v jq > /dev/null; then
            tool=jq
        elif command -v python3 > /dev/null; then
            tool=python3
        else
            die "--write-config needs jq or python3"
        fi
    fi
    if [ -e "$file" ] && ! grep -q '[^[:space:]]' "$file"; then
        echo "Note: $file is empty; treating it as {}."
    fi
    local invalid="$file is not a single JSON object; fix or remove it, then run again"
    tmp="$(umask 077 && mktemp "$dir/.config.json.XXXXXX")"
    trap 'rm -f -- "$tmp"' EXIT
    case "$tool" in
        jq)
            local input=/dev/null
            [ ! -e "$file" ] || input="$file"
            # shellcheck disable=SC2016 # $id is a jq variable
            jq --slurp --arg id "$app_id" '
                if length == 0 then {clientId: $id}
                elif length == 1 and (.[0] | type) == "object" then .[0] + {clientId: $id}
                else error("not a single JSON object") end' "$input" > "$tmp" 2> /dev/null \
                || die "$invalid"
            ;;
        python3)
            python3 -I -c '
import json, os, sys
path, app_id = sys.argv[1], sys.argv[2]
text = ""
if os.path.exists(path):
    with open(path, encoding="utf-8") as f:
        text = f.read()
try:
    config = json.loads(text) if text.strip() else {}
except ValueError:
    sys.exit(1)
if not isinstance(config, dict):
    sys.exit(1)
config["clientId"] = app_id
json.dump(config, sys.stdout, indent=2)
print()
' "$file" "$app_id" > "$tmp" || die "$invalid"
            ;;
        *) die "CREATE_AZURE_APP_JSON_TOOL must be jq or python3" ;;
    esac
    chmod 600 "$tmp"
    mv -f "$tmp" "$file"
    trap - EXIT
    echo "Wrote clientId to $file"
}

do_delete() {
    if [ "$dry_run" = 1 ]; then
        find_apps
        az_run ad app delete --id '<app-id>'
        return
    fi
    check_login
    local apps count
    apps="$(find_apps)"
    count="$(printf '%s' "$apps" | grep -c . || true)"
    if [ "$count" = 0 ]; then
        echo "No app registration named \"$name\"; nothing to delete."
        return
    fi
    [ "$count" = 1 ] || die "several app registrations are named \"$name\": $(echo "$apps" | tr '\n' ' ')- delete the extra ones in the Entra admin center"
    if [ "$yes" = 0 ] && ! confirm "Delete app registration \"$name\" ($apps)?"; then
        echo "Not deleted."
        exit 1
    fi
    az ad app delete --id "$apps"
    echo "Deleted app registration \"$name\" ($apps)."
    echo "Remove \"clientId\" from config.json too if you no longer use it."
}

do_create() {
    if [ "$dry_run" = 1 ]; then
        echo "# Look for an existing registration with this name:"
        find_apps
        echo "# If there is none, create it:"
    else
        check_login
    fi

    local app_id="" apps count
    if [ "$dry_run" = 1 ]; then
        apps=""
    else
        apps="$(find_apps)"
    fi
    count="$(printf '%s' "$apps" | grep -c . || true)"
    local settings=(--sign-in-audience PersonalMicrosoftAccount --is-fallback-public-client true
        --public-client-redirect-uris "$REDIRECT_URI")
    if [ "$count" = 0 ]; then
        # requestedAccessTokenVersion must be 2 for the PersonalMicrosoftAccount audience; one
        # create request carries both.
        app_id="$(az_run ad app create --display-name "$name" --sign-in-audience PersonalMicrosoftAccount \
            --requested-access-token-version 2 --is-fallback-public-client true \
            --public-client-redirect-uris "$REDIRECT_URI" --query appId --output tsv)"
        if [ "$dry_run" = 1 ]; then
            echo "$app_id"
            echo "# Otherwise update it (token version first, so the audience change is accepted):"
            az_run ad app update --id '<app-id>' --requested-access-token-version 2
            az_run ad app update --id '<app-id>' "${settings[@]}"
            app_id='<app-id>'
        else
            [ -n "$app_id" ] || die "az ad app create returned no appId"
            echo "Created app registration \"$name\"."
        fi
    elif [ "$count" = 1 ]; then
        app_id="$apps"
        echo "Reusing app registration \"$name\" ($app_id); updating its settings."
        az_run ad app update --id "$app_id" --requested-access-token-version 2
        az_run ad app update --id "$app_id" "${settings[@]}"
    else
        die "several app registrations are named \"$name\": $(echo "$apps" | tr '\n' ' ')- delete the extra ones or pass --name"
    fi

    # Delegated Graph permission ids, looked up from the Microsoft Graph service principal.
    local scope scope_id wanted=()
    for scope in "${SCOPES[@]}"; do
        scope_id="$(az_run ad sp show --id "$GRAPH_APP_ID" \
            --query "oauth2PermissionScopes[?value=='$scope'].id | [0]" --output tsv)"
        if [ "$dry_run" = 1 ]; then
            echo "$scope_id"
            scope_id="<$scope-id>"
        fi
        [ -n "$scope_id" ] || die "Microsoft Graph has no delegated permission named $scope"
        wanted+=("$scope_id")
    done

    local existing="" missing=() id
    existing="$(az_run ad app show --id "$app_id" \
        --query "requiredResourceAccess[?resourceAppId=='$GRAPH_APP_ID'].resourceAccess[].id" --output tsv)"
    [ "$dry_run" = 0 ] || echo "$existing"
    for id in "${wanted[@]}"; do
        if [ "$dry_run" = 1 ] || ! grep -qxF -- "$id" <<< "$existing"; then
            missing+=("$id=Scope")
        fi
    done
    if [ ${#missing[@]} -gt 0 ]; then
        [ "$dry_run" = 0 ] || echo "# Add the permissions it does not have yet:"
        # No grant/admin consent: personal accounts consent when they first sign in.
        az_run ad app permission add --id "$app_id" --api "$GRAPH_APP_ID" --api-permissions "${missing[@]}" \
            --only-show-errors
    fi

    if [ "$dry_run" = 1 ]; then
        [ "$write_config" = 0 ] || echo "# Then store the appId as \"clientId\" in ${XDG_CONFIG_HOME:-$HOME/.config}/onedrive-wallpaper/config.json"
        return
    fi
    echo
    echo "Application (client) ID: $app_id"
    if [ "$write_config" = 1 ]; then
        write_client_id "$app_id"
        echo "Next: run 'onedrive-wallpaper login' to sign in and choose your photo folder."
    else
        echo "Next: run 'onedrive-wallpaper login' and paste this client ID when asked"
        echo "(or run this script again with --write-config to store it)."
    fi
}

if [ "$delete" = 1 ]; then
    do_delete
else
    do_create
fi
