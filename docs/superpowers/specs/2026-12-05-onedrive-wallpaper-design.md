# OneDrive Photos Wallpaper for KDE Plasma — Design

Date: 2026-12-05
Status: Approved 2026-12-05

## Intent

Show photos from the user's OneDrive photo library as the KDE Plasma desktop wallpaper, **without syncing the library to disk**. The library is tens of thousands of photos; the user's OneDrive also holds a large archive they do not want locally. Existing options (Plasma's folder slideshow + rclone/onedrive client sync) require a local copy, and the built-in slideshow is reported to struggle with very large folders.

Prior-art search (Dec 2026) found no existing Plasma plugin that reads from OneDrive or any personal cloud photo service.

## Goals

- Rotate wallpaper through the whole OneDrive photo library, mostly at random, with an occasional "on this day" photo.
- Never download the library: index metadata only, fetch one screen-sized rendition per displayed photo, keep a small bounded cache.
- Let the user permanently exclude a photo from the desktop ("Never show this photo again").
- Automatically exclude likely non-photos (screenshots, saved images) using configurable rules.
- Work on multiple screens, each showing a different photo, each with its own fill mode and interval.
- Survive network loss: keep showing cached photos.

## Non-goals

- Google Drive / Google Photos or any other provider (no provider abstraction layer).
- Different folders or filters per screen (single shared library and rules; may come later).
- Editing, uploading, or deleting anything on OneDrive (read-only access).
- Work/school (Entra ID) accounts in v1 — personal Microsoft account assumed.
- Lock screen tuning. (The plugin may be selected on the lock screen and should just work as another slot, but it isn't tested or tuned for it.)
- Packaging for distros / KDE Store publication.
- Syncing exclusions between machines (local only in v1; later option: a file in OneDrive's app folder).

## Anti-goals (failure even if it "works")

- Storing full-resolution originals on disk, or anything resembling a sync of the library.
- Freezing, slowing, or crashing `plasmashell` (all heavy work lives outside it).
- Storing the OAuth refresh token in plaintext.
- Repeatedly showing the same handful of photos.
- Showing a photo the user excluded.

## Constraints

- Plasma 6.3 (user is on 6.3.6), Qt 6, Wayland or X11.
- Service in **C#**, targeting **.NET 11** (support ends Nov 2028, same as .NET 10). SQLite (`Microsoft.Data.Sqlite`) for storage.
- Secret Service provider on the user's machine is gnome-keyring (not KWallet); token storage must go through the Secret Service API (libsecret), which works with either.
- Microsoft Graph API for OneDrive personal.
- No root required to install.

## Approaches considered

| | Approach | Trade-off |
|---|---|---|
| A | Everything in QML/JS inside the wallpaper plugin | One package, but token in plaintext config, awkward disk caching, heavy indexing inside plasmashell, duplicate index per screen. |
| **B** | **Background user service + thin QML wallpaper plugin** | **Chosen.** Crash/hang isolation from the desktop, one shared index for all screens, keyring token storage, debuggable from CLI. Cost: two pieces to install (handled by one script). |
| C | Compiled C++ Plasma plugin | Most "native", but much more code, rebuild on Plasma updates, crashes take down plasmashell. |

User chose B, with the service written in C#.

## Architecture

```
┌──────────────── plasmashell ────────────────┐
│ Wallpaper plugin (QML), one instance/screen │
│  - slot id (generated, stored in config)    │
│  - fill mode, interval, caption toggle      │
│  - context menu: Next / Never show again    │
└───────────────┬─────────────────────────────┘
                │ HTTP on 127.0.0.1
┌───────────────▼─────────────────────────────┐
│ onedrive-wallpaper service (C#, systemd     │
│ user unit)                                  │
│  Auth ─ Indexer ─ Picker ─ Fetcher/Cache    │
│  SQLite index      ~/.cache images          │
└───────────────┬─────────────────────────────┘
                │ HTTPS
          Microsoft Graph (OneDrive)
```

### Service components

**Auth**
- MSAL.NET (`Microsoft.Identity.Client`) public client, device-code flow, scopes `Files.Read offline_access` (read-only).
- Token cache persisted via `Microsoft.Identity.Client.Extensions.Msal` using the Linux keyring (libsecret / Secret Service).
- Requires an Azure app registration (public client, "personal Microsoft accounts" audience). Registering now requires an Entra tenant (a free Azure sign-up creates one); README documents the steps. The client ID is configured in the service config file; no shared client ID is shipped.
- Keyring may be locked at login (gnome-keyring under KDE is often not auto-unlocked). The service never falls back to plaintext: it starts, reports `keyring locked` via `/status`, keeps showing cached photos, and retries token access periodically (builder's call on backoff).
- `onedrive-wallpaper login` runs the device-code flow interactively and prints URL + code.

**Indexer**
- **Single root folder** (configurable OneDrive path, asked for at `login` and stored in config). The user's library is organised as `<root>/YYYY/MM/DD/…`. The archive is assumed to live outside the root, so no archive exclusions are needed by default.
- Taken-date resolution order: `photo.takenDateTime` → date parsed from the `YYYY/MM/DD` folder path → `fileSystemInfo.createdDateTime`. The folder date is a reliable fallback for photos without EXIF and is what makes "on this day" work for them.
- Initial full enumeration, then incremental updates via Graph **delta** (`/drive/items/{root}/delta`), storing the delta link. Delta poll every ~30 min and on service start.
- Store per item: content hash (`file.hashes`, quickXorHash/sha1) — items with identical content are treated as one photo (dedup); drive item id, path, name, size, resolved taken date (see order above), `photo.cameraMake/Model` presence, image width/height, mime type, deleted flag.
- Only image MIME types (jpeg, png, heic, webp…); skip video.

**Eligibility rules** (all configurable, applied at pick time so changes take effect without re-index)
- Exclude items the user marked "never show". Undo is a single **"Reset excluded photos (N)"** button in plugin settings (and `onedrive-wallpaper excluded reset`); no per-photo list, no day-level exclude in v1.
- Exclude items with no camera metadata (default on) — catches screenshots and saved images.
- Exclude path patterns (default: `*/Screenshots/*`, `*/WhatsApp*/*`; editable list).
- Minimum resolution (default: long edge ≥ 1600 px).
- Orientation filter: off by default (portrait screens just crop).

**Picker**
- Per slot, on rotation: with probability `p_onthisday` (default 0.2) try "on this day": photos whose taken date has today's month/day in a prior year; if none, same ISO week in prior years; if none, fall through to random. On-this-day candidates exclude any photo shown in the last 30 days (so a small date match can't repeat), and a photo shown by any slot today is never re-picked.
- Random: uniform over eligible photos excluding a **recently-shown set** (shuffle-bag semantics: don't repeat until ~80% of eligible photos have been shown, tracked in SQLite so it survives restarts).
- Never select a photo currently displayed on another slot.
- Prefetch the next pick per slot so rotation is instant.

**Fetcher / cache**
- Download a screen-sized rendition via Graph thumbnails using a **custom size** near the screen's resolution (the preset `large` is ~800 px, too small for a wallpaper). HEIC is thus served as JPEG by Graph.
- Fallback if Graph can't supply a large-enough rendition for an item: download the original into memory, resize locally to screen size, store only the resized JPEG, discard the original. Originals are never written to disk; at a daily rotation the bandwidth is negligible. HEIC originals that can't be decoded locally are skipped.
- Cache dir `~/.cache/onedrive-wallpaper/`, LRU eviction to a cap (default 256 MB).
- Offline: if fetching fails, pick among already-cached eligible photos.

**HTTP API** (Kestrel minimal API bound to `127.0.0.1`, fixed configurable port, default e.g. 47833)
- `GET /slot/{slotId}/current` → JSON `{ photoId, imageUrl, takenDate, isOnThisDay, caption }`; registers slot on first call.
- `POST /slot/{slotId}/next` → advance now.
- `POST /photo/{photoId}/exclude` → mark never-show; any slot showing it advances.
- `GET /image/{photoId}` → cached image bytes.
- `GET /status` → signed-in state, indexed count, eligible count, last sync, errors.
- Slot carries its own interval (sent by plugin); the service owns the timer so all screens are consistent, and the plugin polls `current` (e.g. every 15 s) or long-polls. Builder may choose long-poll vs short-poll.

**CLI** (same binary, subcommands): `login`, `logout`, `status`, `next [slot]`, `exclude-current [slot]`, `excluded reset`, `reindex`, `--version`.

**Storage**: SQLite at `~/.local/share/onedrive-wallpaper/index.db`. Config at `~/.config/onedrive-wallpaper/config.json` (client ID, root folder, rules, cache cap, port, on-this-day probability).

### Wallpaper plugin (QML)

- Plasma 6 wallpaper package, id e.g. `org.kde.onedrivephotos`, installed with `kpackagetool6 -t Plasma/Wallpaper`.
- On first load, generate a UUID slot id and save it in the wallpaper config (per containment = per screen, and per activity if the user uses Plasma activities — each gets its own independent slot; acceptable). Slots not seen for 7 days are pruned by the service.
- Displays the current image with a crossfade. Fill modes: **Scaled and cropped** (default), **Fit with blurred background**.
- Caption (toggle, default on): small corner text, date only, e.g. "14 March 2016" or "On this day · 2016". No location (would require sending GPS to a geocoding service).
- Context menu actions (desktop right-click): **Next photo**, **Never show this photo again** (one click, no confirmation).
- Config page: interval (default 1 day), fill mode, caption toggle, plus read-only service status (signed in? indexed/eligible counts; if not signed in, show "run `onedrive-wallpaper login`").
- If the service is unreachable: keep the last image; show a small unobtrusive indicator in the config page only (not on the desktop).

## Installation

- `install.sh`: `dotnet publish` (framework-dependent, Release) to `~/.local/lib/onedrive-wallpaper/`; symlink CLI to `~/.local/bin/onedrive-wallpaper`; install systemd user unit to `~/.config/systemd/user/onedrive-wallpaper.service`; `systemctl --user enable --now`; `kpackagetool6 -t Plasma/Wallpaper -i plugin/` (or `-u` to upgrade).
- `uninstall.sh` reverses all of the above; leaves cache/index/config unless `--purge`.
- User then runs `onedrive-wallpaper login` once and picks "OneDrive Photos" as the wallpaper type per screen.

## Repository, CI and releases

- Public GitHub repo `MichaelSL/onedrive-kde-wallpaper`, created on first push. License **GPL-2.0-or-later**. Local repo managed with GitButler.
- **No secrets in the repo.** No client ID is shipped; each user registers their own Azure app and puts the client ID in `~/.config/onedrive-wallpaper/config.json` (README walkthrough). `.gitignore` covers config/token/db files defensively. GitHub secret scanning + push protection enabled at repo creation.
- **CI (GitHub Actions, every push and PR):** `dotnet build` + unit tests (fake Graph; no live OneDrive, no CI secrets), `qmllint` on the plugin, `shellcheck` on scripts, `gitleaks`.
- **Release (manual `workflow_dispatch` "Release" button):** computes version `YYYY.MM.DD.N` from today's UTC date with a per-day counter starting at 1 (from existing tags), creates tag `vYYYY.MM.DD.N` (zero-padded, sorts correctly), and publishes a GitHub Release containing: self-contained linux-x64 service binary, the plugin package, and the install script.
- Version strings: padded (`2026.12.05.1`) everywhere user-visible (tag, release title, `--version`); unpadded (`2026.12.5.1`) inside .NET assembly metadata and plugin `metadata.json`.
- `install.sh` supports installing from source (`dotnet publish`) or from a release download.

## Decided by the user

- Whole-library streaming, no sync.
- Exclude photos manually + automatic screenshot filtering.
- Mostly random, occasional "on this day".
- OneDrive only, no provider layer.
- Approach B; service in C#; SQLite.
- Multi-screen: same library, independent picks; portrait screen just uses scaled-and-cropped.
- Defaults: rotate once per day (at local midnight), 256 MB cache.
- Single root folder organised `YYYY/MM/DD`; archive lives outside it.
- Exclusion undo = reset-all in settings; no day-level exclude in v1.
- "No camera info" filter on by default; dedup by content hash; date-only caption.
- Exclusions local per machine in v1; lock screen allowed but not a focus.
- Public GitHub repo, GPL-2.0-or-later, CI + manual date-versioned releases, .NET 11, no secrets in repo.

## Builder's calls (proposed defaults, adjustable)

- Localhost HTTP as the plugin↔service channel.
- Daily rotation is calendar-aligned: the photo changes at local midnight (or on first wake/login after it, if the machine was asleep), so an "on this day" pick matches the actual date it is shown. Intervals shorter than a day are plain elapsed-time timers.
- Defaults: 1-day interval, 20% on-this-day, 256 MB cache, caption on, no-camera-metadata filter on, min long edge 1600 px.
- Long-poll vs short-poll for plugin updates.
- Exact Graph thumbnail size strategy (verify custom-size support on OneDrive personal).
- Project layout, test strategy, logging (journald via stdout).
