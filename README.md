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

It asks for the client ID from the registration above, prints a device-code URL and code to open in a browser, then asks for the OneDrive folder holding your photos (for example `Pictures/Camera Roll`). The service is restarted afterwards and starts indexing.

## Choose the wallpaper per screen

Right-click the desktop, choose **Configure Desktop and Wallpaper**, and for each screen select **OneDrive Photos** as the wallpaper type. Options:

- **Change photo every**: 15 minutes, 1 hour, 6 hours or 1 day (default 1 day)
- **Positioning**: Scaled and cropped (default) or Fit with blurred background
- **Caption**: show or hide the date caption
- **Service port**: must match `Port` in the config file (default 47833)
- **Reset excluded photos**: clears photos you have hidden

Right-click the desktop for **Next photo** and **Never show this photo again**. Each screen gets its own slot, so screens can show different photos.

## Configuration

The service reads `$XDG_CONFIG_HOME/onedrive-wallpaper/config.json` (default `~/.config/onedrive-wallpaper/config.json`). `login` writes `ClientId` and `RootPath`; the rest are optional. After editing, run `systemctl --user restart onedrive-wallpaper`.

| Key | Default | Meaning |
| --- | --- | --- |
| `ClientId` | none | Azure application (client) ID |
| `RootPath` | none | OneDrive folder to use, e.g. `Pictures/Camera Roll` |
| `Port` | `47833` | Local HTTP port (bound to 127.0.0.1 only) |
| `CacheCapBytes` | `268435456` | Maximum size of the downloaded image cache (256 MB) |
| `OnThisDayProbability` | `0.2` | Chance that a pick is a photo taken on today's date in a past year |
| `RequireCameraInfo` | `true` | Only use photos that have camera EXIF data (skips most screenshots and downloads) |
| `ExcludedPathPatterns` | `["*/Screenshots/*", "*/WhatsApp*/*"]` | Path patterns to skip |
| `MinLongEdgePx` | `1600` | Skip photos whose longer side is smaller than this |
| `Orientation` | `Any` | `Any`, `Landscape` or `Portrait` |
| `DeltaPollMinutes` | `30` | How often to check OneDrive for changes |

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
| 130 | Cancelled (Ctrl+C) |

## Troubleshooting

- **Service not running** (exit code 3, or the plugin status says so): `systemctl --user start onedrive-wallpaper`, then check the logs with `journalctl --user -u onedrive-wallpaper`.
- **Keyring locked** (exit code 5): unlock your desktop keyring (KWallet or GNOME Keyring) and retry. The token is never stored anywhere else.
- **Not signed in**: run `onedrive-wallpaper login`.
- **No photos appear**: run `onedrive-wallpaper status` to see how many photos are indexed and eligible. Loosen `MinLongEdgePx`, set `RequireCameraInfo` to `false`, or check `RootPath`, then restart the service.
- **Two screens show the same photo**: re-select the OneDrive Photos wallpaper on one of the screens to give it a fresh slot.
- **Changed `Port`**: set the same port in the plugin settings.

## Privacy

The service only requests the read-only `Files.Read` and `offline_access` permissions and never modifies your OneDrive. The only network traffic is to Microsoft sign-in and Microsoft Graph, to list and download your photos. The index, cache and config stay on your machine; the sign-in token lives only in your keyring. The local HTTP server listens on 127.0.0.1 and rejects POST requests that lack a custom header, so web pages cannot trigger actions. There is no telemetry.

## Versioning and releases

Releases are named by date, `YYYY.MM.DD.N` (for example `v2026.12.05.1`, where N counts releases that day), and are built by the manual "Release" GitHub Actions workflow.

## License

GPL-2.0-or-later. See [LICENSE](LICENSE).
