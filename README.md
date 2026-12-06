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

The service signs in to OneDrive with your own app registration, so you control the access it has.

1. Sign in to the [Microsoft Entra admin center](https://entra.microsoft.com). If your account has no tenant, create a free one first (the Azure free sign-up creates it).
2. Go to **App registrations** and choose **New registration**.
3. Name it anything (for example "OneDrive Wallpaper"). Under **Supported account types** choose **Personal Microsoft accounts only**. Leave the redirect URI empty and register.
4. Open **Authentication**, and under **Advanced settings** set **Allow public client flows** to **Yes**. Save.
5. Open **API permissions**, choose **Add a permission**, then **Microsoft Graph**, **Delegated permissions**, and add `Files.Read`.
6. On the **Overview** page, copy the **Application (client) ID**. You will paste it into `onedrive-wallpaper login`.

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

The service reads `$XDG_CONFIG_HOME/onedrive-wallpaper/config.json` (default `~/.config/onedrive-wallpaper/config.json`). Keys are camelCase, as `login` writes them: it sets `clientId` and `rootPath`; the rest are optional. The running service applies edits automatically within a second, except `port`: after changing it, run `systemctl --user restart onedrive-wallpaper` (`onedrive-wallpaper status` and the plugin settings say so until you do). If an edit leaves the file invalid, the service logs one error and keeps the previous settings until the file is fixed.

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
