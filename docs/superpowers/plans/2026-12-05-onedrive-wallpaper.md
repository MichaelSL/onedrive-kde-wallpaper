# OneDrive Photos Wallpaper Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A KDE Plasma 6 wallpaper that rotates through a OneDrive photo library (tens of thousands of photos) without syncing it, backed by a C# user service.

**Architecture:** A .NET 11 service (`onedrive-wallpaper`, systemd user unit) signs in with MSAL (token in the Secret Service keyring), indexes one OneDrive folder via Graph delta into SQLite, picks photos (shuffle-bag random + "on this day"), fetches screen-sized renditions into a bounded cache, and serves a localhost HTTP API. A thin QML wallpaper plugin per screen polls that API and displays the image. The same binary is the CLI.

**Tech Stack:** C# / .NET 11, ASP.NET Core minimal API (Kestrel), Microsoft.Data.Sqlite, Microsoft.Identity.Client + Microsoft.Identity.Client.Extensions.Msal, SkiaSharp (+ NativeAssets.Linux.NoDependencies), System.CommandLine 2.x, xUnit + Microsoft.Extensions.TimeProvider.Testing + Microsoft.AspNetCore.TestHost; QML (Plasma 6 `WallpaperItem`, QtQuick.Effects); bash; GitHub Actions.

**Spec:** `docs/superpowers/specs/2026-12-05-onedrive-wallpaper-design.md`

## Global Constraints

- Target framework `net11.0`; assembly name `onedrive-wallpaper`; root namespace `OneDriveWallpaper`.
- License GPL-2.0-or-later (SPDX header `// SPDX-License-Identifier: GPL-2.0-or-later` on every source file).
- Read-only Graph scopes: `Files.Read offline_access`; authority `https://login.microsoftonline.com/consumers`.
- No secrets, client IDs or tokens in the repo. Token cache only in the Secret Service keyring — never a plaintext fallback.
- Paths: config `$XDG_CONFIG_HOME/onedrive-wallpaper/config.json` (default `~/.config/...`), DB `$XDG_DATA_HOME/onedrive-wallpaper/index.db` (default `~/.local/share/...`), cache `$XDG_CACHE_HOME/onedrive-wallpaper/` (default `~/.cache/...`).
- Defaults: port `47833`, cache cap `268435456` bytes (256 MB), on-this-day probability `0.2`, camera-info filter on, excluded path patterns `*/Screenshots/*` and `*/WhatsApp*/*`, min long edge `1600`, delta poll `30` min, plugin interval `1440` min (1 day), caption on, fill mode "Scaled and cropped".
- HTTP server binds `127.0.0.1` only. Every POST requires header `X-OneDrive-Wallpaper: 1` (else 403) so browser pages cannot trigger actions.
- Versions: user-visible padded `YYYY.MM.DD.N` (e.g. `2026.12.05.1`); .NET `Version` and plugin `metadata.json` unpadded (`2026.12.5.1`). Dev builds: `0.0.0.0` / `0.0.0-dev`.
- Captions: `"d MMMM yyyy"` with invariant culture (e.g. `14 March 2016`); on-this-day: `On this day · 2016`.
- Taken date: use the calendar date of `photo.takenDateTime` exactly as returned (no time-zone conversion; EXIF is wall-clock).
- Version control: GitButler (`but`), branch `michael/v1-implementation`. Do not push until Task 15.

## Review Focus

1. **Empty or still-indexing library / zero eligible photos** — `current` returns `photoId: null` with `state` `"indexing"` or `"no_photos"`; plugin keeps the previous image; nothing throws. Test in Task 8.
2. **Delta token expired (Graph `410 Gone` / `resyncRequired`)** — indexer drops the delta link and re-enumerates without duplicating rows or losing exclusions. Test in Task 5.
3. **Graph throttling (`429`/`503` with `Retry-After`)** — client waits the given delay and retries (max 5), never tight-loops. Test in Task 4.
4. **Service restart or machine asleep across midnights / DST change** — the current photo per slot survives restart (persisted), and exactly one rotation happens on the first poll after the local date changes. Test in Task 8.
5. **Current photo deleted on OneDrive, or moved into an excluded path** — it is never picked again; `GET /image` for an already-cached rendition still serves it until the next rotation. Tests in Tasks 5 and 8.

---

## File Structure

```
.gitignore  LICENSE  README.md  Directory.Build.props  OneDriveWallpaper.slnx
src/OneDriveWallpaper/
  OneDriveWallpaper.csproj
  Program.cs                      # CLI entry (System.CommandLine)
  VersionInfo.cs
  Config/AppConfig.cs  Config/AppPaths.cs  Config/ConfigStore.cs
  Index/IndexStore.cs             # SQLite schema + all queries
  Index/Records.cs                # DriveItemRecord, EligiblePhoto, ...
  Index/Indexer.cs                # delta sync orchestration
  Graph/IGraphClient.cs  Graph/GraphClient.cs  Graph/GraphModels.cs
  Picking/EligibilityRules.cs  Picking/Picker.cs  Picking/IRandomSource.cs
  Slots/SlotService.cs  Slots/Rotation.cs  Slots/Caption.cs
  Images/ImageTools.cs  Images/ImageCache.cs  Images/ImageFetcher.cs
  Auth/ITokenProvider.cs  Auth/MsalTokenProvider.cs
  Api/ApiEndpoints.cs  Api/ServiceHost.cs  Api/IndexerWorker.cs
  Cli/Commands.cs  Cli/ServiceApiClient.cs
tests/OneDriveWallpaper.Tests/
  OneDriveWallpaper.Tests.csproj
  Fakes/FakeGraphClient.cs  Fakes/FixedRandom.cs  Fakes/StubHttpHandler.cs  Fakes/FakeTokenProvider.cs
  ConfigTests.cs  IndexStoreTests.cs  GraphClientTests.cs  IndexerTests.cs  EligibilityTests.cs
  PickerTests.cs  RotationTests.cs  SlotServiceTests.cs  ImageTests.cs  ApiTests.cs  CliTests.cs  VersionTests.cs
plugin/
  metadata.json
  contents/config/main.xml
  contents/ui/main.qml  contents/ui/config.qml
packaging/onedrive-wallpaper.service
install.sh  uninstall.sh
scripts/next-version.sh  scripts/test-next-version.sh
.github/workflows/ci.yml  .github/workflows/release.yml
```

---

### Task 1: Repository, solution skeleton, version, CI

**Files:**
- Create: `.gitignore`, `LICENSE`, `README.md` (skeleton), `Directory.Build.props`, `OneDriveWallpaper.slnx`, `src/OneDriveWallpaper/OneDriveWallpaper.csproj`, `src/OneDriveWallpaper/Program.cs`, `src/OneDriveWallpaper/VersionInfo.cs`, `tests/OneDriveWallpaper.Tests/OneDriveWallpaper.Tests.csproj`, `tests/OneDriveWallpaper.Tests/VersionTests.cs`, `.github/workflows/ci.yml`

**Interfaces:**
- Produces: `static class VersionInfo { static string Display { get; } static string Format(string? informationalVersion); }`

- [ ] **Step 1: Initialise the repo with GitButler.** Use the gitbutler skill's recipe for a fresh repo: `git init -b main`, an initial commit on `main` containing `docs/` (spec + this plan), `LICENSE` (GPL-2.0 text: `gh api licenses/gpl-2.0 --jq .body > LICENSE`) and `.gitignore`, then `but setup` and work on branch `michael/v1-implementation`. `.gitignore` must include: `bin/ obj/ dist/ *.user .vs/ .idea/ config.json *.db *.db-* msal*.cache* .env*`.

- [ ] **Step 2: Create projects.** `Directory.Build.props`: `Version=0.0.0.0`, `InformationalVersion=0.0.0-dev`, `IncludeSourceRevisionInInformationalVersion=false`, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `LangVersion=latest`. Service project `Microsoft.NET.Sdk.Web`, `OutputType=Exe`, `AssemblyName=onedrive-wallpaper`, `InvariantGlobalization=true`. Test project xUnit referencing the service project. Solution `OneDriveWallpaper.slnx` (`dotnet new sln --format slnx`).

- [ ] **Step 3: Write the failing test** (`VersionTests.cs`)

```csharp
[Theory]
[InlineData("2026.12.05.1+abc123", "2026.12.05.1")]
[InlineData("2026.12.05.1", "2026.12.05.1")]
[InlineData(null, "0.0.0-dev")]
public void Format_strips_metadata(string? input, string expected) =>
    Assert.Equal(expected, VersionInfo.Format(input));
```

- [ ] **Step 4:** `dotnet test` → FAIL (`VersionInfo` not defined).
- [ ] **Step 5: Implement `VersionInfo`** (reads `AssemblyInformationalVersionAttribute`, strips `+…`, null → `0.0.0-dev`). `Program.cs`: `--version` prints `VersionInfo.Display` (temporary minimal arg check; replaced in Task 11).
- [ ] **Step 6:** `dotnet test` → PASS; `dotnet run --project src/OneDriveWallpaper -- --version` prints `0.0.0-dev`.
- [ ] **Step 7: CI workflow** `.github/workflows/ci.yml`, triggers `push` and `pull_request`:
  - job `dotnet` (ubuntu-24.04): `actions/setup-dotnet@v4` with `dotnet-version: 11.0.x`, `dotnet restore`, `dotnet build --no-restore -c Release`, `dotnet test --no-build -c Release`.
  - job `gitleaks`: checkout with `fetch-depth: 0`, `gitleaks/gitleaks-action@v2` (env `GITHUB_TOKEN`).
  - (lint job added in Tasks 12/13.)
- [ ] **Step 8: Commit** `but commit -b michael/v1-implementation -m "chore: solution skeleton, version info, CI"`

---

### Task 2: Config and paths

**Files:** Create `src/.../Config/AppConfig.cs`, `AppPaths.cs`, `ConfigStore.cs`; Test `ConfigTests.cs`

**Interfaces:**
- Produces:
  - `enum OrientationFilter { Any, Landscape, Portrait }`
  - `sealed record AppConfig { string? ClientId; string? RootPath; int Port = 47833; long CacheCapBytes = 268435456; double OnThisDayProbability = 0.2; bool RequireCameraInfo = true; string[] ExcludedPathPatterns = ["*/Screenshots/*", "*/WhatsApp*/*"]; int MinLongEdgePx = 1600; OrientationFilter Orientation = Any; int DeltaPollMinutes = 30; }` (init-only properties, JSON camelCase)
  - `sealed record AppPaths(string ConfigFile, string DatabaseFile, string CacheDir) { static AppPaths FromEnvironment(); }`
  - `sealed class ConfigStore(string path) { AppConfig Load(); void Save(AppConfig config); }`

- [ ] **Step 1: Failing tests**
  - `Load_missing_file_returns_defaults` → `Port == 47833`, `CacheCapBytes == 268435456`, `ExcludedPathPatterns` equals the two defaults.
  - `Load_partial_file_keeps_defaults_for_missing_keys` → file `{"clientId":"abc"}` → `ClientId=="abc"`, `MinLongEdgePx==1600`.
  - `Save_then_load_roundtrips` and `Save_creates_directory_with_0700_and_file_0600` (check `File.GetUnixFileMode`).
  - `FromEnvironment_honours_xdg_vars` (set `XDG_CONFIG_HOME`, `XDG_DATA_HOME`, `XDG_CACHE_HOME` to temp dirs; restore after).
- [ ] **Step 2:** run → FAIL.
- [ ] **Step 3: Implement** with `System.Text.Json` (`JsonSerializerDefaults.Web`, enums as strings, indented). Invalid JSON → throw `InvalidOperationException` naming the file.
- [ ] **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat: config file and XDG paths`

---

### Task 3: Index store (SQLite schema, items, folders, paths, dedup)

**Files:** Create `Index/IndexStore.cs`, `Index/Records.cs`; Test `IndexStoreTests.cs`

**Interfaces:**
- Produces:
  - `sealed record DriveItemRecord(string Id, string ParentId, string Name, string Hash, string MimeType, int? Width, int? Height, DateOnly? TakenDate, DateTimeOffset CreatedAt, bool HasCamera, long Size)`
  - `sealed record EligibleCandidate(long PhotoId, string ItemId, string RelPath, DateOnly TakenDate, int? Width, int? Height, bool HasCamera)`
  - `sealed class IndexStore : IDisposable` — thread-safe (single connection guarded by a lock):
    - `IndexStore(string dbPath)`; `static IndexStore OpenInMemory()`
    - `void SetRoot(string rootFolderId)`; `string? GetRoot()`
    - `void UpsertFolder(string id, string name, string? parentId)`
    - `void UpsertItem(DriveItemRecord item)` — creates/links a `photos` row by `Hash`
    - `void MarkDeleted(string id)` — item or folder (folder deletion marks descendants deleted at `RebuildPaths`)
    - `void RebuildPaths()` — recursive CTE from root: sets `items.rel_path` (e.g. `2016/03/14/IMG_1.jpg`) and recomputes `items.taken_date` for **every** item as `exif_taken_date` ?? date from the `YYYY/MM/DD` path prefix ?? `CreatedAt` date (so moving a file between date folders updates it); items not under root → `rel_path = NULL` (ineligible)
    - `string? GetDeltaLink()`; `void SetDeltaLink(string? link)`
    - `void ResetIndex()` — clears items, folders, delta link; **keeps** `photos`, `exclusions`, `shown`, `slots`
    - `IReadOnlyList<EligibleCandidate> GetCandidates()` — one row per photo (representative = lowest `item_id` among non-deleted items with non-null `rel_path`), excluded photos omitted
    - `(int Indexed, int Excluded) GetCounts()`
    - `void Exclude(long photoId)`; `int ResetExclusions()`
    - `string? GetItemIdForPhoto(long photoId)` (representative, non-deleted)
- Schema (`PRAGMA user_version = 1`, WAL): `meta(key PK, value)`, `folders(id PK, name, parent_id, deleted)`, `photos(id INTEGER PK, hash UNIQUE)`, `items(id PK, photo_id, parent_id, name, mime, width, height, exif_taken_date, taken_date, created_at, has_camera, size, rel_path, deleted)`, `exclusions(photo_id PK, at)`, `shown(photo_id, slot_id, at, epoch)`, `slots(id PK, interval_min, width, height, current_photo, current_on_this_day, shown_since, next_photo, last_seen)`, `cache_entries(file PK, photo_id, bytes, last_access)`. Later tasks add methods over these tables; schema is created here.

- [ ] **Step 1: Failing tests**
  - `Duplicate_hashes_yield_one_candidate` — two items same hash in `root/2016/03/14` → `GetCandidates().Count == 1`.
  - `Path_and_date_fallback_from_folders` — folders root→`2016`→`03`→`14`, item with `TakenDate=null` → candidate `RelPath=="2016/03/14/a.jpg"`, `TakenDate==new DateOnly(2016,3,14)`.
  - `Explicit_taken_date_wins_over_folder` — `TakenDate=2015-01-02` in folder `2016/03/14` → `2015-01-02`.
  - `Non_dated_folder_falls_back_to_created_at`.
  - `Moving_item_to_other_date_folder_updates_date` (no EXIF date; re-upsert with new parent, `RebuildPaths()`).
  - `Items_outside_root_are_not_candidates`.
  - `Deleted_folder_hides_descendants` — `MarkDeleted(folder)` + `RebuildPaths()` → 0 candidates.
  - `Children_before_parents_still_resolve` — upsert item, then its folders, then `RebuildPaths()` → path resolved.
  - `Excluded_photo_not_candidate_and_reset_restores` — `ResetExclusions()` returns 1, candidate back.
  - `ResetIndex_keeps_exclusions` — exclude, `ResetIndex()`, re-upsert same hash → still excluded.
  - `Reopen_file_db_preserves_data` (temp file).
- [ ] **Step 2:** run → FAIL.
- [ ] **Step 3: Implement.** `RebuildPaths` uses `WITH RECURSIVE tree(id, path) AS (SELECT root,'' UNION ALL SELECT f.id, tree.path || f.name || '/' FROM folders f JOIN tree ON f.parent_id = tree.id WHERE f.deleted = 0)`; date-from-path regex `^(\d{4})/(\d{2})/(\d{2})/` validated with `DateOnly.TryParse`.
- [ ] **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat: SQLite index store with dedup and path-derived dates`

---

### Task 4: Graph client

**Files:** Create `Graph/IGraphClient.cs`, `Graph/GraphClient.cs`, `Graph/GraphModels.cs`, `Auth/ITokenProvider.cs`; Test `GraphClientTests.cs`, `Fakes/StubHttpHandler.cs`, `Fakes/FakeTokenProvider.cs`

**Interfaces:**
- Produces:
  - `enum AuthState { NotConfigured, NotSignedIn, KeyringLocked, SignedIn }`
  - `interface ITokenProvider { AuthState State { get; } Task<string?> GetAccessTokenAsync(CancellationToken ct); }`
  - `sealed record DeltaEntry(string Id, string Name, string? ParentId, bool IsFolder, bool IsDeleted, DriveItemRecord? File)` — `File` non-null only for image files (mime `image/*`); videos and other files produce `File == null` and `IsFolder == false`
  - `sealed record DeltaPage(IReadOnlyList<DeltaEntry> Entries, string? NextLink, string? DeltaLink)`
  - `sealed class ResyncRequiredException : Exception`; `sealed class GraphUnavailableException : Exception` (network/auth failure)
  - `interface IGraphClient { Task<string> ResolveFolderIdAsync(string path, CancellationToken ct); Task<DeltaPage> GetDeltaPageAsync(string? linkOrNull, string rootFolderId, CancellationToken ct); Task<byte[]?> GetThumbnailAsync(string itemId, int width, int height, CancellationToken ct); Task<byte[]> GetContentAsync(string itemId, CancellationToken ct); }`
  - `sealed class GraphClient(HttpClient http, ITokenProvider tokens, Func<TimeSpan, CancellationToken, Task>? delay = null) : IGraphClient` (base `https://graph.microsoft.com/v1.0`)

- [ ] **Step 1: Failing tests** (stub handler records requests, returns canned JSON):
  - `Delta_first_page_uses_folder_delta_url` → request `GET /me/drive/items/{root}/delta`; `null` link means initial.
  - `Delta_parses_files_folders_deleted` — fixture with a folder, a jpeg (`photo.takenDateTime "2016-03-14T23:30:00Z"`, `photo.cameraMake`, `image.width/height`, `file.hashes.quickXorHash`, `file.mimeType`), a video, a `deleted` facet → expected `DeltaEntry` values; jpeg `TakenDate == 2016-03-14` (no TZ shift); hash prefers `quickXorHash`, falls back to `sha1Hash`, then `sha256Hash`, then `"id:" + itemId` (never null). Missing `image` facet → `Width`/`Height` null.
  - `Delta_returns_next_and_delta_links`.
  - `Delta_410_throws_ResyncRequired`.
  - `Throttled_429_waits_retry_after_and_retries` — first 429 `Retry-After: 7`, then 200 → delay callback received `7s`, 2 requests. `Gives_up_after_5_attempts` → `GraphUnavailableException`.
  - `Thumbnail_requests_custom_size` → `GET /me/drive/items/{id}/thumbnails?select=c{w}x{h}` then GET of returned `value[0].c{w}x{h}.url`; missing → `null`.
  - `No_token_throws_GraphUnavailable` (provider returns null) and `Bearer_header_set`.
  - `ResolveFolderId_url_encodes_path` → `GET /me/drive/root:/Pictures%2FCamera%20Roll:` style (`root:/{escaped segments}:`).
- [ ] **Step 2:** run → FAIL.
- [ ] **Step 3: Implement** with `System.Text.Json` DTOs in `GraphModels.cs`. Retry on 429/503 honouring `Retry-After` (seconds; default 5 s), max 5 attempts; `HttpRequestException` → `GraphUnavailableException`. Thumbnail URLs are pre-authenticated (send without bearer).
- [ ] **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat: Microsoft Graph client with delta, thumbnails, throttling`

---

### Task 5: Indexer

**Files:** Create `Index/Indexer.cs`; Test `IndexerTests.cs`, `Fakes/FakeGraphClient.cs`

**Interfaces:**
- Consumes: `IGraphClient`, `IndexStore`, `AppConfig.RootPath`
- Produces: `sealed class Indexer(IGraphClient graph, IndexStore store, ILogger<Indexer> log) { Task<IndexResult> SyncAsync(string rootPath, bool full, CancellationToken ct); }`, `sealed record IndexResult(int Upserted, int Deleted, bool WasFull)`
- `FakeGraphClient` (test): scripted delta pages keyed by link, thumbnail/content dictionaries, call counters.

- [ ] **Step 1: Failing tests**
  - `First_sync_resolves_root_pages_until_delta_link` — 2 pages → all items present, `GetDeltaLink()` = final delta link, `GetRoot()` = resolved id.
  - `Incremental_sync_uses_stored_delta_link`.
  - `Deleted_entries_are_marked_deleted`.
  - `Resync_required_resets_and_refetches_without_duplicates_or_losing_exclusions` (Review Focus 2) — exclude a photo, next call throws `ResyncRequiredException`, then full pages → candidate count unchanged, excluded still excluded.
  - `Root_path_change_triggers_full_sync` — stored root id differs from resolved id → `ResetIndex` + full.
  - `Item_moved_into_excluded_folder_updates_path` (Review Focus 5, index half).
- [ ] **Step 2:** run → FAIL.
- [ ] **Step 3: Implement.** Loop pages: folders → `UpsertFolder`, image files → `UpsertItem`, deleted → `MarkDeleted`; root entry itself (id == root) → `UpsertFolder(root, "", null)`. Save delta link only after the final page; `RebuildPaths()` once at end. `full == true` → `ResetIndex()` first.
- [ ] **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat: delta indexer with resync handling`

---

### Task 6: Eligibility rules and picker

**Files:** Create `Picking/EligibilityRules.cs`, `Picking/Picker.cs`, `Picking/IRandomSource.cs`; add to `IndexStore`: `RecordShown`, `GetShownInEpoch`, `GetShownSince`, `GetEpoch`, `IncrementEpoch`; Test `EligibilityTests.cs`, `PickerTests.cs`, `Fakes/FixedRandom.cs`

**Interfaces:**
- Consumes: `IndexStore.GetCandidates()`, `AppConfig`
- Produces:
  - `sealed record EligibilityRules(bool RequireCameraInfo, IReadOnlyList<string> ExcludedPathPatterns, int MinLongEdgePx, OrientationFilter Orientation) { static EligibilityRules From(AppConfig c); bool IsEligible(EligibleCandidate p); }`
  - `interface IRandomSource { double NextDouble(); int Next(int maxExclusive); }` + `sealed class SystemRandom : IRandomSource`
  - `IndexStore`: `void RecordShown(long photoId, string slotId, DateTimeOffset at)` (stores current epoch); `IReadOnlySet<long> GetShownInEpoch()`; `IReadOnlySet<long> GetShownSince(DateTimeOffset since)`; `int GetEpoch()`; `void IncrementEpoch()`
  - `sealed record PickResult(long PhotoId, bool IsOnThisDay)`
  - `sealed class Picker(IndexStore store, IRandomSource rng) { PickResult? Pick(EligibilityRules rules, double pOnThisDay, DateOnly today, DateTimeOffset now, DateTimeOffset startOfToday, IReadOnlySet<long> busy); }` — `today`/`startOfToday` are computed by the caller in the user's local time zone; `Pick` never records anything (callers call `RecordShown`)

Algorithm (pin exactly):
```
eligible = candidates where rules.IsEligible
if eligible empty → null
if rng.NextDouble() < pOnThisDay:
    recent = GetShownSince(now - 30 days) ∪ GetShownSince(startOfToday) ∪ busy
    pool = eligible where TakenDate.Year < today.Year and (Month,Day) == (today.Month,today.Day), minus recent
    (Feb 29 photos count for Feb 28 in non-leap years)
    if empty: pool = eligible where Year < today.Year and ISOWeek.GetWeekOfYear(TakenDate) == ISOWeek.GetWeekOfYear(today), minus recent
    if non-empty → PickResult(pool[rng.Next(pool.Count)], true)
fresh = eligible − GetShownInEpoch() − busy
if fresh.Count <= 0.2 * eligible.Count: IncrementEpoch(); fresh = eligible − busy − GetShownSince(startOfToday)
if fresh empty: fresh = eligible − busy; if empty → null
→ PickResult(fresh[rng.Next(fresh.Count)], false)
```
(Candidates are ordered by `PhotoId` so `FixedRandom` tests are deterministic.)

- [ ] **Step 1: Failing tests**
  - Eligibility: `No_camera_excluded_when_required`, `Path_patterns_case_insensitive_glob` (`Pictures`-relative path `2020/01/01/Screenshots/x.png` matches `*/Screenshots/*`; `*/WhatsApp*/*` matches `WhatsApp Images`), `Min_long_edge_uses_max_of_width_height`, `Unknown_dimensions_are_eligible` (min-resolution and orientation rules apply only when width/height are known), `Orientation_filter`.
  - Picker: `Returns_null_when_nothing_eligible`; `Random_pick_avoids_busy`; `Shuffle_bag_no_repeat_until_80_percent` (10 photos; the test calls `RecordShown` after each pick; picks 1–8 all distinct and epoch unchanged; pick 9 sees `fresh.Count == 2 <= 2` and increments the epoch); `On_this_day_prefers_same_month_day_prior_year`; `On_this_day_falls_back_to_iso_week_then_random`; `On_this_day_skips_photos_shown_in_last_30_days`; `On_this_day_ignores_current_year`; `Feb29_photo_eligible_on_Feb28_non_leap`.
- [ ] **Step 2:** run → FAIL.
- [ ] **Step 3: Implement.** Glob → regex (`*` → `.*`, `?` → `.`, anchored, `RegexOptions.IgnoreCase`), matched against `"/" + RelPath` so leading `*/` matches top-level folders too.
- [ ] **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat: eligibility rules and shuffle-bag picker with on-this-day`

---

### Task 7: Images, cache, fetcher

**Files:** Create `Images/ImageTools.cs`, `Images/ImageCache.cs`, `Images/ImageFetcher.cs`; add `IndexStore` cache-entry methods; Test `ImageTests.cs`

**Interfaces:**
- Produces:
  - `static class ImageTools { (int W, int H)? Probe(byte[] data); (int W, int H) CoverSize(int srcW, int srcH, int targetW, int targetH); byte[] ResizeToJpeg(byte[] data, int w, int h, int quality = 90); }` — `CoverSize`: scale `s = min(1, max(tw/sw, th/sh))`, returns `(ceil(sw*s), ceil(sh*s))`. `Probe` returns null for undecodable data (e.g. HEIC).
  - `sealed record CachedRendition(long PhotoId, int W, int H, string Path)`; `sealed class ImageCache(string dir, IndexStore store, long capBytes) { string? TryGet(long photoId, int w, int h); CachedRendition Put(long photoId, int w, int h, byte[] jpeg); CachedRendition? TryGetAny(long photoId); IReadOnlyList<CachedRendition> All(); void Evict(IReadOnlySet<long> pinned); }` — file name `{photoId}_{w}x{h}.jpg`; `TryGet` updates `last_access`; `Evict` removes least-recently-accessed unpinned files until total ≤ cap.
  - `IndexStore`: `void UpsertCacheEntry(string file, long photoId, long bytes, DateTimeOffset at)`, `void TouchCacheEntry(string file, DateTimeOffset at)`, `IReadOnlyList<(string File, long PhotoId, long Bytes, DateTimeOffset LastAccess)> GetCacheEntries()`, `void DeleteCacheEntry(string file)`, `(int? W, int? H) GetPhotoSize(long photoId)`
  - `sealed class ImageFetcher(IGraphClient graph, IndexStore store, ImageCache cache) { Task<CachedRendition?> EnsureAsync(long photoId, int screenW, int screenH, CancellationToken ct); }` — returns the cached rendition (with its actual rendition `W`/`H`) or null (offline / undecodable / deleted).

Fetch rule: target `(rw, rh) = CoverSize(photoW, photoH, screenW, screenH)` (unknown photo size → `(screenW, screenH)`); cache hit on exact `(rw, rh)` key. Else `GetThumbnailAsync(item, rw, rh)`; accept if probed size covers ≥ 90% of `(rw, rh)` on both axes; else `GetContentAsync` → `Probe` null → return null; else `ResizeToJpeg(content, rw, rh)`. Write only the resized JPEG; never write the original. `GraphUnavailableException` → null.

- [ ] **Step 1: Failing tests** (generate test JPEGs/PNGs in-memory with SkiaSharp)
  - `CoverSize_landscape_photo_on_1080p` → `(4000,3000)` on `(1920,1080)` = `(1920,1440)`; portrait `(3000,4000)` → `(1920,2560)`; small photo never upscaled.
  - `Uses_thumbnail_when_large_enough` → content never requested.
  - `Falls_back_to_original_when_thumbnail_small_and_writes_only_resized` → cached file dimensions = target; cache dir contains exactly one file.
  - `Undecodable_original_returns_null` (bytes `"ftypheic..."`).
  - `Exif_rotated_original_is_resized_upright` (JPEG with EXIF orientation 6 → output is portrait).
  - `Offline_returns_null_and_writes_nothing`.
  - `Cache_hit_skips_graph`.
  - `Evict_respects_cap_and_pins` — cap 2 files' worth, 3 files, oldest pinned → newest-unpinned-but-older removed.
- [ ] **Step 2:** run → FAIL.
- [ ] **Step 3: Implement** with SkiaSharp: decode via `SKCodec.Create` and apply `codec.EncodedOrigin` (rotate/flip) **before** resizing, swapping width/height for 90°/270° origins, so locally resized originals are upright (`Probe` also reports oriented size); then `Resize` with `SKSamplingOptions(SKCubicResampler.Mitchell)`, `Encode(SKEncodedImageFormat.Jpeg, quality)`); writes via temp file + atomic rename.
- [ ] **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat: rendition fetcher with thumbnail-first, resize fallback, LRU cache`

---

### Task 8: Slots, rotation, captions

**Files:** Create `Slots/Rotation.cs`, `Slots/Caption.cs`, `Slots/SlotService.cs`; add `IndexStore` slot methods; Test `RotationTests.cs`, `SlotServiceTests.cs`

**Interfaces:**
- Consumes: `Picker`, `ImageFetcher`, `ImageCache`, `IndexStore`, `AppConfig`, `TimeProvider`
- Produces:
  - `static class Rotation { bool IsDue(DateTimeOffset shownSince, DateTimeOffset now, int intervalMinutes, TimeZoneInfo tz); }` — `intervalMinutes >= 1440`: due when `localDate(now) - localDate(shownSince) >= intervalMinutes / 1440` days; else `now - shownSince >= interval`.
  - `static class Caption { string For(DateOnly taken, bool onThisDay); }`
  - `sealed record SlotView(long? PhotoId, string? ImageUrl, string? TakenDate, bool IsOnThisDay, string? Caption, string State)` — `State ∈ {"ok","indexing","no_photos","offline"}`; `ImageUrl = "/image/{id}?w={rendition.W}&h={rendition.H}"` — always the actual cached rendition size, never the screen size; `TakenDate` ISO `yyyy-MM-dd`.
  - `IndexStore`: `SlotRow? GetSlot(string id)`, `void SaveSlot(SlotRow row)`, `IReadOnlyList<SlotRow> GetSlots()`, `int PruneSlots(DateTimeOffset seenBefore)`; `sealed record SlotRow(string Id, int IntervalMin, int Width, int Height, long? CurrentPhoto, bool CurrentOnThisDay, DateTimeOffset? ShownSince, long? NextPhoto, DateTimeOffset LastSeen)`
  - `sealed class SlotService(IndexStore store, Picker picker, ImageFetcher fetcher, ImageCache cache, Func<AppConfig> config, TimeProvider time, TimeZoneInfo tz)`:
    - (`config` is a `Func<AppConfig>` so a reloaded config takes effect without restart)
    - `Task<SlotView> GetCurrentAsync(string slotId, int w, int h, int intervalMinutes, CancellationToken ct)` — upsert slot (w/h/interval/last_seen); rotate if no current, current no longer eligible/deleted, or `Rotation.IsDue`
    - `Task<SlotView> NextAsync(string slotId, CancellationToken ct)`; `Task NextAllAsync(CancellationToken ct)`
    - `Task ExcludeAsync(long photoId, CancellationToken ct)` — excludes, then rotates every slot showing it
    - `int ResetExclusions()`
    - `Func<bool> IsIndexing` property set by the host (for `"indexing"` state)
    - `Task PendingPrefetch { get; }` — completes when all in-flight background prefetches finish (tests await it; never throws)
  - All mutations serialised with one `SemaphoreSlim`.

Rotate = `picker.Pick(busy = other slots' current+next)`, then `fetcher.EnsureAsync`; on null fetch retry up to 5 different picks, then fall back to a random eligible photo among `cache.All()` renditions, using that rendition's own size in `ImageUrl` (state `"offline"`), else keep current. On success: `RecordShown`, `SaveSlot` (prefer the slot's `NextPhoto` if set and still eligible), then pick+fetch a new `NextPhoto` in the background (fire-and-forget task observed for exceptions), then `cache.Evict(pinned = all slots' current+next)`. Prune slots with `LastSeen` older than 7 days on every `GetCurrentAsync`.

- [ ] **Step 1: Failing tests** (`FakeTimeProvider`, `TimeZoneInfo` built for `Europe/Berlin`)
  - Rotation: `Daily_rotates_after_local_midnight_not_24h` (shown 23:50 → due at 00:01); `Daily_not_due_same_day`; `Asleep_three_midnights_rotates_once` (Review Focus 4: one `IsDue` true, then after rotate not due); `Dst_change_day_still_one_rotation`; `Short_interval_elapsed`.
  - Caption: `"14 March 2016"`, `"On this day · 2016"`.
  - SlotService: `Empty_index_returns_indexing_or_no_photos_without_throwing` (Review Focus 1); `Two_slots_never_show_same_photo`; `Current_persists_across_service_restart` (new `SlotService` over same DB, same `photoId`, no rotation); `Exclude_rotates_slots_showing_it`; `Deleted_current_photo_rotates_on_next_poll` (Review Focus 5); `Cached_image_still_served_after_delete_until_rotation`; `Offline_falls_back_to_cached_photo`; `Stale_slots_pruned_after_7_days`; `Prefetched_next_is_used_on_rotation`.
- [ ] **Step 2:** run → FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat: per-screen slots with calendar-aligned rotation`

---

### Task 9: Auth (MSAL + keyring)

**Files:** Create `Auth/MsalTokenProvider.cs`; Test `AuthTests.cs` (state mapping only)

**Interfaces:**
- Consumes: `ITokenProvider`, `AuthState` (Task 4), `AppConfig.ClientId`
- Produces: `sealed class MsalTokenProvider : ITokenProvider { static Task<MsalTokenProvider> CreateAsync(string? clientId, TimeProvider time, ILogger log); Task LoginWithDeviceCodeAsync(Func<string, Task> showMessage, CancellationToken ct); Task LogoutAsync(); }`

Details: `PublicClientApplicationBuilder.Create(clientId).WithAuthority("https://login.microsoftonline.com/consumers").WithDefaultRedirectUri()`. Cache: `StorageCreationPropertiesBuilder("msal.cache", <data dir>).WithLinuxKeyring(schemaName: "io.github.michaelsl.onedrive-wallpaper", collection: MsalCacheHelper.LinuxKeyRingDefaultCollection, secretLabel: "OneDrive Wallpaper token cache", attribute1: new("Version","1"), attribute2: new("Product","onedrive-wallpaper"))` — **no** `WithLinuxUnprotectedFile`. `MsalCacheHelper.VerifyPersistence()` failure → `KeyringLocked`; retry verification on `GetAccessTokenAsync` at most once per 60 s. Null/empty client id → `NotConfigured`. No account / `MsalUiRequiredException` → `NotSignedIn`. Scopes `Files.Read offline_access`.

- [ ] **Step 1: Failing test** `Null_client_id_is_NotConfigured_and_returns_no_token`.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5: Manual verification (needs the user's Azure client ID; ask the user before running):** after Task 11, also run a live index and report how many items lack width/height or hash; `onedrive-wallpaper login` prints a device code; after approval `secret-tool search Product onedrive-wallpaper` shows an entry; `msal.cache` in the data dir may exist (MSAL's change-detection dummy) but must not contain a token (`grep -c refresh_token` → 0).
- [ ] **Step 6: Commit** `feat: MSAL device-code auth with keyring-only token cache`

---

### Task 10: HTTP API and service host

**Files:** Create `Api/ApiEndpoints.cs`, `Api/ServiceHost.cs`, `Api/IndexerWorker.cs`; Test `ApiTests.cs`

**Interfaces:**
- Consumes: `SlotService`, `Indexer`, `ImageCache`, `IndexStore`, `ITokenProvider`, `AppConfig`
- Produces:
  - `static class ServiceHost { WebApplication Build(ServiceDeps deps, Action<WebApplicationBuilder>? configure = null); }` (tests pass `b => b.WebHost.UseTestServer()`; `Microsoft.AspNetCore.TestHost` is referenced only by the test project) with `sealed record ServiceDeps(AppConfig Config, IndexStore Store, IGraphClient Graph, ITokenProvider Tokens, TimeProvider Time, TimeZoneInfo Zone, IRandomSource Random, string CacheDir)`
  - `sealed class IndexerWorker : BackgroundService` — sync on start then every `DeltaPollMinutes`; `void RequestFullReindex()`; exposes `bool IsIndexing`, `DateTimeOffset? LastSync`, `string? LastError`; skips (and records `LastError`) while auth state ≠ `SignedIn` or `RootPath` null, rechecking every 60 s.
  - Endpoints (JSON camelCase):
    - `GET /status` → `{ version, authState, rootPath, indexing, indexedCount, eligibleCount, excludedCount, lastSync, lastError, slots: [{ id, photoId, lastSeen }] }`
    - `GET /slot/{slotId}/current?w=&h=&interval=` → `SlotView` (defaults w=1920, h=1080, interval=1440; clamp w,h to 256..8192, interval ≥ 1)
    - `POST /slot/{slotId}/next` → `SlotView`; `POST /slots/next` → 204
    - `POST /photo/{photoId}/exclude` → 204
    - `POST /excluded/reset` → `{ reset: n }`
    - `POST /reindex` → 202
    - `GET /image/{photoId}?w=&h=` → `image/jpeg` from cache (exact `w`×`h` rendition, else `TryGetAny`), `Cache-Control: max-age=86400`; 404 if not cached (never fetches)
  - POST without `X-OneDrive-Wallpaper: 1` → 403. Bind `http://127.0.0.1:{Port}`.

- [ ] **Step 1: Failing tests** (TestServer, `FakeGraphClient`, `FakeTokenProvider(SignedIn)`)
  - `Post_without_header_is_403`; `Status_reports_counts_and_auth_state`; `Current_returns_photo_and_image_is_served`; `Image_not_cached_is_404`; `Exclude_then_reset_roundtrip`; `Reindex_returns_202_and_triggers_full_sync`; `Bad_query_values_are_clamped`.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5: Commit** `feat: localhost HTTP API and background indexer`

---

### Task 11: CLI

**Files:** Modify `Program.cs`; Create `Cli/Commands.cs`, `Cli/ServiceApiClient.cs`; Test `CliTests.cs`

**Interfaces:**
- Consumes: `ServiceHost`, `MsalTokenProvider`, `ConfigStore`, `AppPaths`, `GraphClient`, API from Task 10
- Produces: `static class Commands { RootCommand Build(CliEnv env); }` where `sealed record CliEnv(TextReader In, TextWriter Out, TextWriter Err, AppPaths Paths, Func<int, ServiceApiClient> Api)`; `sealed class ServiceApiClient(HttpClient http)` with `GetStatusAsync`, `NextAsync(string? slot)`, `ExcludeCurrentAsync(string slot)`, `ResetExclusionsAsync`, `ReindexAsync`.

Commands (System.CommandLine 2.x): `serve`; `login`; `logout`; `status`; `next [--slot ID]` (no slot → `POST /slots/next`); `exclude-current [--slot ID]` (no slot and exactly one slot → that slot; several → exit 2 listing slot ids); `excluded reset`; `reindex`; `--version` is System.CommandLine's built-in `RootCommand` option (do **not** add another — duplicate alias throws); it prints the informational version, which equals `VersionInfo.Display` because `IncludeSourceRevisionInInformationalVersion=false`.
`login`: if `ClientId` empty prompt `Azure app client ID: `; device code via `MsalTokenProvider`; prompt `OneDrive photo folder (e.g. Pictures/Camera Roll): ` (default current `RootPath`); verify with `ResolveFolderIdAsync`; save config; then if `systemctl --user is-active onedrive-wallpaper` succeeds, run `systemctl --user restart onedrive-wallpaper` (the running service only reads config and creates its token provider at start-up) and print that it was restarted. Service not running → commands other than `serve`/`login`/`logout` print `Service not running. Start it with: systemctl --user start onedrive-wallpaper` and exit 3.

- [ ] **Step 1: Failing tests:** `Status_prints_human_summary` (fake API handler), `Exclude_current_requires_slot_when_several`, `Service_down_exits_3_with_hint`, `Version_prints_display`.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** run → PASS.
- [ ] **Step 5:** `dotnet run --project src/OneDriveWallpaper -- serve` starts, `curl -s 127.0.0.1:47833/status` → JSON with `"authState":"NotConfigured"` (or `NotSignedIn`).
- [ ] **Step 6: Commit** `feat: CLI commands`

---

### Task 12: Plasma wallpaper plugin

**Files:** Create `plugin/metadata.json`, `plugin/contents/config/main.xml`, `plugin/contents/ui/main.qml`, `plugin/contents/ui/config.qml`; Modify `.github/workflows/ci.yml` (lint job)

**Interfaces:**
- Consumes: HTTP API (Task 10).
- Produces: KPackage id `io.github.michaelsl.onedrivephotos`, name `OneDrive Photos`, `KPackageStructure: Plasma/Wallpaper`, `X-Plasma-API-Minimum-Version: 6.0`, `Version: 0.0.0.0`, license `GPL-2.0-or-later`.

Config keys (`main.xml`, group `General`): `SlotId` String `""`; `IntervalMinutes` Int `1440`; `FillMode` Int `0` (0 = Scaled and cropped, 1 = Fit with blurred background); `ShowCaption` Bool `true`; `ServicePort` Int `47833`.

`main.qml` (root `WallpaperItem`):
- On completion: if `configuration.SlotId` empty → generate RFC4122 v4 UUID in JS, assign, `configuration.writeConfig()`.
- Poll every 15 s (and immediately on start and on config change): `GET http://127.0.0.1:{port}/slot/{SlotId}/current?w={width*Screen.devicePixelRatio}&h=…&interval={IntervalMinutes}`. If `photoId` changed → load `imageUrl` into the hidden of two `Image` layers (`asynchronous: true`, `cache: false`), crossfade 1 s when `status === Image.Ready`. Errors/non-200 → keep current image.
- Fill 0: `Image.PreserveAspectCrop`. Fill 1: foreground `PreserveAspectFit` over a `PreserveAspectCrop` copy with `MultiEffect { blurEnabled: true; blur: 1.0; blurMax: 64 }`.
- Caption: bottom-right `PlasmaComponents.Label`/`Text`, white, small drop shadow (`MultiEffect shadowEnabled`), margin `Kirigami.Units.largeSpacing * 2`, visible if `ShowCaption` and caption non-empty.
- `contextualActions`: `PlasmaCore.Action { text: i18n("Next photo"); icon.name: "go-next" }` → `POST /slot/{id}/next`; `PlasmaCore.Action { text: i18n("Never show this photo again"); icon.name: "edit-delete"; enabled: currentPhotoId !== null }` → `POST /photo/{id}/exclude` then re-poll. All POSTs set header `X-OneDrive-Wallpaper: 1`.

`config.qml` (`Kirigami.FormLayout`): `cfg_IntervalMinutes` ComboBox (15 min, 1 h, 6 h, 1 day = 15/60/360/1440); `cfg_FillMode` ComboBox; `cfg_ShowCaption` CheckBox; `cfg_ServicePort` SpinBox; status line from `GET /status` (“Signed in · 23,410 photos indexed · 19,882 eligible”, or “Not signed in — run `onedrive-wallpaper login`”, or “Service not running — `systemctl --user start onedrive-wallpaper`”); button “Reset excluded photos (N)” → `POST /excluded/reset`, disabled when N = 0.

- [ ] **Step 1: Lint locally:** `/usr/lib/qt6/bin/qmllint plugin/contents/ui/*.qml` with Plasma-module import warnings disabled (check exact flags in `qmllint --help`; e.g. `-I` for import paths if available locally) → no syntax errors.
- [ ] **Step 2: CI lint job:** Ubuntu 24.04 ships Qt 6.4 without Plasma modules or `QtQuick.Effects`, so CI does a **syntax-only** check: `sudo apt-get install -y qt6-declarative-dev-tools shellcheck`, then `/usr/lib/qt6/bin/qmlformat` on each QML file (non-zero exit on parse errors) with output discarded. Full `qmllint` stays a local step (Step 1).
- [ ] **Step 3: Manual verification (local):** `kpackagetool6 -t Plasma/Wallpaper -i plugin` (or `-u`), choose *OneDrive Photos* for one screen; with the service running and signed in, a photo appears with caption; right-click shows both actions; two screens show different photos; stopping the service keeps the image.
- [ ] **Step 4: Commit** `feat: Plasma 6 wallpaper plugin`

---

### Task 13: Install, uninstall, systemd unit

**Files:** Create `packaging/onedrive-wallpaper.service`, `install.sh`, `uninstall.sh`; Modify `ci.yml` (shellcheck)

Unit:
```ini
[Unit]
Description=OneDrive Photos wallpaper service
After=graphical-session.target
PartOf=graphical-session.target

[Service]
ExecStart=%h/.local/lib/onedrive-wallpaper/onedrive-wallpaper serve
Restart=on-failure
RestartSec=10

[Install]
WantedBy=graphical-session.target
```

`install.sh` (`set -euo pipefail`, no root, refuses to run as root): if `bin/onedrive-wallpaper` exists next to the script (release archive) → copy it to `~/.local/lib/onedrive-wallpaper/`; else if `src/OneDriveWallpaper` exists → `dotnet publish src/OneDriveWallpaper -c Release -o ~/.local/lib/onedrive-wallpaper` (framework-dependent) and write a drop-in `~/.config/systemd/user/onedrive-wallpaper.service.d/dotnet.conf` with `Environment=DOTNET_ROOT=<dirname of readlink -f $(command -v dotnet)>` (systemd user services don't see a `~/.dotnet` PATH). Symlink `~/.local/bin/onedrive-wallpaper`; install unit to `~/.config/systemd/user/`; `systemctl --user daemon-reload && systemctl --user enable --now onedrive-wallpaper` (restart if already active); `kpackagetool6 -t Plasma/Wallpaper -u plugin || kpackagetool6 -t Plasma/Wallpaper -i plugin`. Print next steps (`onedrive-wallpaper login`, then pick “OneDrive Photos” in Desktop and Wallpaper settings). Warn if `~/.local/bin` is not on `PATH`.
`uninstall.sh [--purge]`: disable/stop unit, remove unit and its `.service.d` drop-in dir, symlink, lib dir, `kpackagetool6 -t Plasma/Wallpaper -r io.github.michaelsl.onedrivephotos`; `--purge` also removes config, data and cache dirs and runs `onedrive-wallpaper logout` first if available.

- [ ] **Step 1:** `shellcheck install.sh uninstall.sh` → clean. Add to CI lint job.
- [ ] **Step 2: Manual verification:** `./install.sh` from the repo → `systemctl --user status onedrive-wallpaper` active, `onedrive-wallpaper status` responds, plugin listed by `kpackagetool6 -t Plasma/Wallpaper -l`. `./uninstall.sh` removes all; re-run `./install.sh` is idempotent.
- [ ] **Step 3: Commit** `feat: install/uninstall scripts and systemd user unit`

---

### Task 14: Release workflow, versioning, README

**Files:** Create `scripts/next-version.sh`, `scripts/test-next-version.sh`, `.github/workflows/release.yml`; Modify `README.md`, `ci.yml`

`next-version.sh`: reads `DATE_OVERRIDE` (format `YYYY-MM-DD`) or `date -u +%F`; finds max `N` among `git tag -l "v${YYYY}.${MM}.${DD}.*"`; prints two lines: `padded=YYYY.MM.DD.N` and `numeric=YYYY.M.D.N` (leading zeros stripped from month/day via `$((10#$MM))`), suitable for `>> "$GITHUB_OUTPUT"`.

- [ ] **Step 1: Failing test** `scripts/test-next-version.sh`: temp git repo, `DATE_OVERRIDE=2026-12-05` → `padded=2026.12.05.1`, `numeric=2026.12.5.1`; after tagging `v2026.12.05.1` and `v2026.12.05.2` → `.3`; tag `v2026.12.04.9` doesn't affect it. Run → FAIL (script missing).
- [ ] **Step 2:** implement `next-version.sh`; run test → PASS; add both to CI lint (shellcheck + run test).
- [ ] **Step 3: `release.yml`** — `on: workflow_dispatch`, `permissions: contents: write`, ubuntu-24.04: checkout `fetch-depth: 0`; setup-dotnet `11.0.x`; `dotnet test -c Release`; compute version; `dotnet publish src/OneDriveWallpaper -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:Version=$numeric -p:InformationalVersion=$padded -o out/bin`; `jq --arg v "$numeric" '.KPlugin.Version=$v' plugin/metadata.json` into a staged copy; assemble `dist/onedrive-wallpaper-$padded-linux-x64/{bin/onedrive-wallpaper,plugin/,packaging/onedrive-wallpaper.service,install.sh,uninstall.sh,LICENSE,README.md}`; `tar -czf` it plus `sha256sum > …tar.gz.sha256`; `gh release create "v$padded" --title "v$padded" --target "$GITHUB_SHA" --generate-notes dist/*.tar.gz dist/*.sha256` (env `GH_TOKEN: ${{ github.token }}`).
- [ ] **Step 4: README**: what it is; requirements (Plasma 6, Secret Service keyring); Azure app registration walkthrough (create free Entra tenant if needed → App registrations → New → “Personal Microsoft accounts only” → Authentication → “Allow public client flows: Yes” → API permissions `Files.Read` (delegated) → copy Application (client) ID); install from release or source; `onedrive-wallpaper login`; choosing the wallpaper per screen; config file keys with defaults; CLI reference; troubleshooting (keyring locked, service not running, `journalctl --user -u onedrive-wallpaper`); privacy (read-only, nothing leaves your machine except Graph calls).
- [ ] **Step 5: Commit** `feat: date-versioned release workflow and README`

---

### Task 15: Publish to GitHub (requires the user's go-ahead)

- [ ] **Step 1:** Ask the user to confirm before creating the public repo and pushing.
- [ ] **Step 2:** `gh repo create MichaelSL/onedrive-kde-wallpaper --public --description "KDE Plasma 6 wallpaper that shows photos from a OneDrive folder without syncing it"`; enable scanning: `gh api -X PATCH repos/MichaelSL/onedrive-kde-wallpaper -f 'security_and_analysis[secret_scanning][status]=enabled' -f 'security_and_analysis[secret_scanning_push_protection][status]=enabled'`.
- [ ] **Step 3:** Run gitleaks locally over history (`gitleaks git .` if installed, else rely on CI) → no findings. Push `main` and the branch with `but push` (per gitbutler skill); open no PR unless the user asks.
- [ ] **Step 4:** `gh run watch` → CI green.

---

## Addendum (2026-12-05, after final review)

User decisions: fix the open final-review issues; reload config live using the .NET options/change-token machinery (`IOptionsMonitor<AppConfig>`) where it makes sense; provide detailed Azure app registration instructions, preferably as a step-by-step `az` CLI script.

### Task 16: Final-review residual fixes

- Rotation must not hold the global gate through hanging network fetches. In `SlotService`: every `fetcher.EnsureAsync` call runs under a linked CTS with a **20 s** per-fetch timeout; `OperationCanceledException` when the service token is not cancelled counts as a failed fetch (null). In `ChooseAsync`, after the first fetch that fails for a network reason (`GraphUnavailableException` / timeout) skip directly to the cache fallback. `ExcludeAsync` records the exclusion in the store **before** waiting for the gate (store is thread-safe), and any poll for a slot whose current photo is excluded returns without that photo even while another rotation holds the gate (fast path checks exclusion without the gate). Tests: hanging fake Graph (never completes) → a rotation finishes within the timeout budget using the cache fallback; exclude while a rotation is stuck → the next `/current` for that slot does not return the excluded photo within 1 s.
- `IndexStore` migration: detect the `slots.provisional` column via `pragma_table_info` and run the ALTER + `user_version` write in one transaction; opening a DB whose `user_version` was reset to 1 but already has the column must not fail. Test.
- `install.sh`: build/copy into `"$LIB_DIR.new"` (same guard), then replace `LIB_DIR` atomically (`rm -rf` old, `mv` new); a failed publish leaves the old install intact. Dry-run output updated.
- `ImageFetcher`: if the content download throws `GraphUnavailableException` after a usable-but-small thumbnail was obtained, use the thumbnail. Test.
- Prefetch: strictly at most one in flight per slot (a rotation-started prefetch supersedes or waits for the older one; no two concurrent prefetches for the same slot). Test.

### Task 17: Live config reload (`IOptionsMonitor<AppConfig>`)

- Register `AppConfig` with the options system backed by the existing, tested `ConfigStore.Load` (defaults for missing keys, clear errors) — do **not** use `ConfigurationBinder` (array binding appends to default arrays). Provide change notifications with an `IOptionsChangeTokenSource<AppConfig>` from a `PhysicalFileProvider` watching `config.json` in the config dir (create the dir 0700 if missing). Debounce bursts (editors write several times) by ~500 ms.
- Invalid JSON on reload: log one clear error and keep the last good config (never crash, never fall back to defaults silently).
- Consumers read `IOptionsMonitor<AppConfig>.CurrentValue` (no captured copies): `SlotService` (rules, on-this-day probability, cache cap via `ImageCache`), `IndexerWorker` (root path, poll interval), `/status`.
- `RootPath` change → `IndexerWorker` wakes immediately (Indexer already does a full resync on root change). `DeltaPollMinutes` change → takes effect on the next wait (wake the loop). `CacheCapBytes` change → `ImageCache` uses the new cap at next evict. Rules change → eligible cache invalidated (rules are part of its key already).
- `ClientId` change → the token provider is rebuilt: introduce `ReloadingTokenProvider : ITokenProvider, IDisposable` that owns the current `MsalTokenProvider`, recreates it when `ClientId` changes, and forwards calls; State reflects the current inner provider.
- Sign-in made by the `login` CLI process must be picked up without restart: in `NotSignedIn` state, `MsalTokenProvider.GetAccessTokenAsync` re-reads accounts from the (shared, keyring-backed) cache at most once per 60 s. Test with the existing cache seam.
- `Port` change → cannot rebind live: log a warning "Port change requires `systemctl --user restart onedrive-wallpaper`" and keep serving on the old port; `/status` exposes `restartRequired: true`.
- `login` no longer restarts the service; it saves config and, if the service is reachable, calls `POST /reindex` only when the root folder changed. README updated (config section: edits apply live except `port`).
- Tests: change file → monitor value updates (use a temp dir; await change with timeout); invalid JSON keeps last good; ClientId change swaps provider; root change triggers full sync; port change sets restartRequired.

### Task 18: Azure app registration — script and detailed docs

- `scripts/create-azure-app.sh` (bash, `set -euo pipefail`, shellcheck-clean, SPDX header), using the Azure CLI:
  1. Checks `az` is installed and logged in (`az account show`); otherwise prints how to `az login` — including that a personal Microsoft account needs an Entra tenant (`az login --allow-no-subscriptions`, and how to get a free tenant).
  2. Creates (or reuses by display name, idempotent) an app registration "OneDrive Photos Wallpaper (<hostname>)" with sign-in audience **personal Microsoft accounts only**, public client flows enabled (`isFallbackPublicClient: true`), `api.requestedAccessTokenVersion = 2` (required for personal-account audience), and the native-client redirect URI `https://login.microsoftonline.com/common/oauth2/nativeclient`.
  3. Adds delegated Microsoft Graph permissions `Files.Read` and `offline_access`, resolving the permission ids at runtime from the Graph service principal (`az ad sp show --id 00000003-0000-0000-c000-000000000000`) rather than hard-coding them. No admin consent (personal accounts consent at sign-in).
  4. Prints the Application (client) ID and, with `--write-config`, merges `clientId` into `~/.config/onedrive-wallpaper/config.json` (preserving other keys; uses `jq` if available, else python3) — never prints or stores secrets (none are created).
  5. `--delete` removes the app registration it created (by display name), with confirmation.
  6. `--dry-run` prints the `az` commands without running them.
- Verify every `az` subcommand and flag against current Azure CLI docs (Microsoft Learn) and `az ad app create --help` on the local CLI (2.94.0) — do not rely on memory. Run the script in `--dry-run` locally; do not create a real app registration (the user runs it).
- README: replace the registration section with (a) "Quick setup: `scripts/create-azure-app.sh --write-config`" and (b) a detailed manual portal walkthrough (every click/field: tenant creation, App registrations → New registration, supported account types = "Personal Microsoft accounts only", Authentication → "Allow public client flows" = Yes, redirect URI, Manifest `requestedAccessTokenVersion: 2` if the portal requires it, API permissions → Microsoft Graph → Delegated → Files.Read + offline_access, copy client ID), plus troubleshooting for common sign-in errors (AADSTS50020 / AADSTS700016 / unauthorized_client "public client flows not enabled" / AADSTS9002346 personal-accounts-only).
- CI: shellcheck covers the new script.
