# OneDrive KDE Wallpaper

A KDE Plasma wallpaper plugin ("OneDrive Photos") backed by a small local .NET service. The service indexes a folder of your OneDrive photos and the plugin shows them as your desktop wallpaper, one photo at a time, with an optional date caption ("14 March 2016", or "On this day · 2016").

Features: per-screen rotation, a mix of random photos and "on this day" photos, filters (camera-info only, minimum size, excluded folders, orientation), and a right-click "Never show this photo again".

## Requirements

- KDE Plasma 6 (`kpackagetool6`) and a systemd user session
- A Secret Service keyring (KWallet or GNOME Keyring) that is unlocked; the sign-in token is stored only there
- A personal Microsoft account with photos in OneDrive
- A free Azure app registration (below). No client ID ships with this project.
- To install from source: the .NET 11 SDK

## Azure app registration

The service signs in to OneDrive with your own app registration, so you control the access it has. The registration signs in **personal Microsoft accounts only**, is a public client (device-code sign-in, no secret), and asks for the delegated Microsoft Graph permissions `Files.Read` and `offline_access` only.

An app registration has to live in a Microsoft Entra tenant (directory), even though it signs in personal accounts. A personal Microsoft account (outlook.com, hotmail.com, live.com) does not come with one. If you have none, create a [free Azure account](https://azure.microsoft.com/free/) with your Microsoft account: sign-up creates a tenant and makes you its Global Administrator. The Microsoft 365 Developer Program sandbox is only for qualifying subscribers, so the free Azure account is the usual route.

### Quick setup (Azure CLI)

With the [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) installed, run the script from the extracted release archive or a clone of this repository:

```sh
az login --allow-no-subscriptions      # --allow-no-subscriptions: the tenant needs no Azure subscription
scripts/create-azure-app.sh --write-config
onedrive-wallpaper login               # after Install below: signs in and asks for the photo folder
```

The `login` command exists only once the service is installed (see [Install](#install) below), so install first or run it afterwards.

The script creates the registration "OneDrive Photos Wallpaper (<hostname>)", adds the permissions (looking their ids up from Microsoft Graph), prints the **Application (client) ID**, and with `--write-config` stores it as `clientId` in `config.json` (other keys are kept). Running it again reuses the registration with that name and brings its settings up to date (its public-client redirect URIs are replaced by the native-client URI). Other options: `--name <display name>`, `--dry-run` (print the `az` commands without running them; needs no sign-in), `--delete` (remove the registration, asks first; `--yes` skips the question), `--help`.

If `az ad app create` is refused as not authorized because you signed in to the CLI with the personal Microsoft account that owns the tenant, use the Manual setup below, or create a user `you@<tenant>.onmicrosoft.com` in the tenant (**Entra ID** → **Users** → **New user**), give it a role that may register apps (for example **Application Developer**), and `az login --allow-no-subscriptions` as that user.

### Manual setup (Entra admin center)

1. Sign in to the [Microsoft Entra admin center](https://entra.microsoft.com) with the account that owns your tenant. If you have several directories, pick the right one with the **Settings** icon (top bar) → **Directories + subscriptions**.
2. Browse to **Entra ID** → **App registrations** and choose **New registration**.
3. Fill in the form:
   - **Name**: anything, for example "OneDrive Photos Wallpaper".
   - **Supported account types**: **Personal Microsoft accounts only**.
   - **Redirect URI**: platform **Public client/native (mobile & desktop)**, value `https://login.microsoftonline.com/common/oauth2/nativeclient`.
   - Choose **Register**.
4. Open **Authentication**. Under **Advanced settings**, set **Allow public client flows** (**Enable the following mobile and desktop flows**) to **Yes**, then **Save**. Device-code sign-in fails without it.
5. Open **Manifest** and check that `"requestedAccessTokenVersion"` (inside `"api"`) is `2`; personal-account apps require it. If it is `null` or `1`, change it to `2` and **Save**.
6. Open **API permissions** → **Add a permission** → **Microsoft Graph** → **Delegated permissions**. Search for and tick `Files.Read` and `offline_access`, then **Add permissions**. Skip **Grant admin consent**: you agree to the permissions yourself the first time you sign in.
7. On the **Overview** page, copy the **Application (client) ID**. Paste it when `onedrive-wallpaper login` asks for it, or put it in `config.json` as `clientId`.

### Sign-in errors

`onedrive-wallpaper login` shows the Microsoft error code when sign-in fails:

- **AADSTS700016** (application not found in the directory): the client ID is wrong, or the registration was deleted. Check `clientId` in `config.json` against the **Overview** page, or rerun the script.
- **AADSTS7000218** (request body must contain `client_assertion` or `client_secret`): public client flows are off. Set **Allow public client flows** to **Yes** (step 4), or rerun the script.
- **AADSTS9002332** (application is configured for use by Microsoft Entra users only) or **AADSTS50020** (user account does not exist in tenant): the registration does not accept personal accounts. Rerun the script, which sets the audience, or in **Manifest** set `"requestedAccessTokenVersion": 2` first and then `"signInAudience": "PersonalMicrosoftAccount"`. Or register a new app with **Personal Microsoft accounts only**.
- **AADSTS65001** (the user hasn't consented to use the application): the permission prompt was declined or skipped. Run `onedrive-wallpaper login` again and accept it.
- A work or school account cannot sign in: the registration is for personal Microsoft accounts only, so sign in with the personal account that holds your OneDrive photos.

## Install

### From a release

Download the `onedrive-wallpaper-<version>-linux-x64.tar.gz` archive (and its `.sha256`) from the [Releases](https://github.com/MichaelSL/onedrive-kde-wallpaper/releases) page, then:

```sh
sha256sum -c onedrive-wallpaper-*.tar.gz.sha256
tar -xzf onedrive-wallpaper-*.tar.gz
cd onedrive-wallpaper-*-linux-x64
./install.sh
```

The release binary is self-contained; no .NET runtime is needed.

### From source

```sh
git clone https://github.com/MichaelSL/onedrive-kde-wallpaper.git
cd onedrive-kde-wallpaper
./install.sh
```

The installer (as your own user, never root) puts the service in `~/.local/lib/onedrive-wallpaper`, links `~/.local/bin/onedrive-wallpaper`, installs and starts the systemd user unit `onedrive-wallpaper`, and installs the Plasma plugin. Make sure `~/.local/bin` is on your `PATH`.

To remove everything, run `./uninstall.sh`; add `--purge` to also sign out and delete the config, index and cache.

## Sign in

```sh
onedrive-wallpaper login
```

It asks for the client ID from the registration above, prints a device-code URL and code to open in a browser, then asks for the OneDrive folder holding your photos (for example `Pictures/Camera Roll`). The running service picks up the sign-in and the folder by itself (within about a minute) and starts indexing; if it is not running, start it with `systemctl --user start onedrive-wallpaper`.

## Choose the wallpaper per screen

Right-click the desktop, choose **Configure Desktop and Wallpaper**, and for each screen select **OneDrive Photos** as the wallpaper type. Options:

- **Change photo every**: 15 minutes, 1 hour, 6 hours or 1 day (default 1 day)
- **Positioning**: Scaled and cropped (default) or Fit with blurred background
- **Caption**: show or hide the date caption
- **Service port**: must match `port` in the config file (default 47833)
- **Reset excluded photos**: clears photos you have hidden
- **Use a new slot for this screen**: gives the screen a fresh slot after you click Apply (see Troubleshooting)

Right-click the desktop for **Next photo** and **Never show this photo again**. Each screen gets its own slot, so screens can show different photos. Slots that have not been seen for 7 days (screens you removed, or slots created by other local programs) are pruned automatically.

## Configuration

The service reads `$XDG_CONFIG_HOME/onedrive-wallpaper/config.json` (default `~/.config/onedrive-wallpaper/config.json`). Keys are camelCase, as `login` writes them: it sets `clientId` and `rootPath`; the rest are optional. The running service applies edits automatically within a second, except `port`: after changing it, run `systemctl --user restart onedrive-wallpaper`. Until you do, the service keeps listening on the old port, so the CLI (which reads the new port) and the plugin (once pointed at it) report "Service not reachable on port N" and repeat that hint. If an edit leaves the file invalid, the service logs one error and keeps the previous settings until the file is fixed.

| Key | Default | Meaning |
| --- | --- | --- |
| `clientId` | none | Azure application (client) ID |
| `rootPath` | none | OneDrive folder to use, e.g. `Pictures/Camera Roll` |
| `port` | `47833` | Local HTTP port (bound to 127.0.0.1 only) |
| `cacheCapBytes` | `268435456` | Maximum size of the downloaded image cache (256 MB) |
| `onThisDayProbability` | `0.2` | Chance that a pick is a photo taken on today's date in a past year |
| `requireCameraInfo` | `true` | Only use photos that have camera EXIF data (skips most screenshots and downloads) |
| `excludedPathPatterns` | `["*/Screenshots/*", "*/WhatsApp*/*"]` | Path patterns to skip |
| `minLongEdgePx` | `1600` | Skip photos whose longer side is smaller than this |
| `orientation` | `Any` | `Any`, `Landscape` or `Portrait` |
| `deltaPollMinutes` | `30` | How often to check OneDrive for changes |

Other locations: index database `~/.local/share/onedrive-wallpaper/index.db`, image cache `~/.cache/onedrive-wallpaper/` (honouring `XDG_DATA_HOME` and `XDG_CACHE_HOME`).

## Command line

```
onedrive-wallpaper serve                   run the service (used by systemd)
onedrive-wallpaper login                   sign in and choose the photo folder
onedrive-wallpaper logout                  sign out and remove the stored token
onedrive-wallpaper status                  show service and slot status
onedrive-wallpaper next [--slot ID]        show the next photo
onedrive-wallpaper exclude-current [--slot ID]   never show the current photo again
onedrive-wallpaper excluded reset          clear all exclusions
onedrive-wallpaper reindex                 rebuild the photo index
onedrive-wallpaper --version               print the version (YYYY.MM.DD.N)
```

`--slot` is only needed when several screens are active; `status` lists slot IDs.

| Exit code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | Unexpected response from the service |
| 2 | Usage error, or ambiguous slot (use `--slot`) |
| 3 | Service not running |
| 4 | OneDrive folder not found |
| 5 | Keyring locked |
| 6 | Sign-in failed |
| 78 | Invalid config file (`serve`; systemd does not restart the service) |
| 130 | Cancelled (Ctrl+C) |

## Troubleshooting

- **Service not running** (exit code 3, or the plugin status says so): `systemctl --user start onedrive-wallpaper`, then check the logs with `journalctl --user -u onedrive-wallpaper`.
- **Keyring locked** (exit code 5): unlock your desktop keyring (KWallet or GNOME Keyring) and retry. The token is never stored anywhere else.
- **Not signed in**: run `onedrive-wallpaper login`.
- **No photos appear**: run `onedrive-wallpaper status` to see how many photos are indexed and eligible. Loosen `minLongEdgePx`, set `requireCameraInfo` to `false`, or check `rootPath`; changes apply without a restart.
- **Two screens show the same photo**: their settings share one slot (for example after copying wallpaper settings between screens). Open the wallpaper settings of one screen, click **Use a new slot for this screen**, then **Apply**.
- **Changed `port`**: restart the service (`systemctl --user restart onedrive-wallpaper`) and set the same port in the plugin settings.
- **Service exits with status 78**: `config.json` is invalid; `journalctl --user -u onedrive-wallpaper` shows the error. Fix the file, then `systemctl --user restart onedrive-wallpaper`.

## Privacy

The service only requests the read-only `Files.Read` and `offline_access` permissions and never modifies your OneDrive. The only network traffic is to Microsoft sign-in and Microsoft Graph, to list and download your photos. The index, cache and config stay on your machine; the sign-in token lives only in your keyring. The local HTTP server listens on 127.0.0.1 and rejects POST requests that lack a custom header, so web pages cannot trigger actions. Note that 127.0.0.1 is reachable by every local user and program on the machine, so they can fetch the cached wallpaper images and status from the service; the index and cache directories themselves are private to your user. There is no telemetry.

## Versioning and releases

Releases are named by date, `YYYY.MM.DD.N` (for example `v2026.12.05.1`, where N counts releases that day), and are built by the manual "Release" GitHub Actions workflow.

## License

GPL-2.0-or-later. See [LICENSE](LICENSE).
