# Changelog

## [1.0.0-beta.4.3] - 2026-12-30

### Fixed
- Live Light/Dark theme switching now repaints converter- and code-behind-bound brushes immediately without leaving the Library page. `ThemeBrushProxy` resolves colours from the explicit `ThemeDictionaries[Light|Dark|HighContrast]` entry (copying `Color` and `Opacity`) and is refreshed centrally from `MainWindow`'s root theme and colour hooks; `DisplayModePicker` now uses the same proxy. This updates the list/detail status words, metadata chip, footer drop hint and picker glyphs in place; previously they could keep the previous theme's colour until navigating away and back.
- The TorrServer `--version` probe retries once when a freshly written executable times out on first launch (cold antivirus scan), and failure cleanup no longer masks the original download error with a locked-file exception.

### Changed
- Documented the existing close-to-tray lifecycle in README and the Settings > System tray toggle hint (en-US, ru-RU, zh-CN): closing the main window with the tray icon enabled hides it and keeps TorrServer running; the widget is part of the same process; **Window** reopens the main window; **Quit** stops an app-owned TorrServer and exits completely. No lifecycle behaviour was changed.

### Known Limitations
- Automated Debug and Release tests pass (925/925 each). Live Light/Dark switches were verified at runtime on the local desktop with an isolated data root copy; High Contrast was verified by theme-dictionary resolution and build only, not switched at runtime. A live self-update between published GitHub releases was not exercised for Beta 4.3.

## [1.0.0-beta.4.2] - 2026-12-29

### Fixed
- Startup recovery now performs rollback through the copied update helper outside the install directory and exits before WinUI loads, instead of trying to overwrite the running executable and loaded DLLs from inside the installed app. Files whose content already matches the backup are skipped.
- Normal startup exits before loading UI when the update helper holds the mutex and the journal phase is `Pending`, `BackingUp`, `Applying`, `Verifying` or `RollbackIncomplete`, or when `AwaitingLaunch` belongs to another version. The helper releases the mutex before relaunching the installed application after a failure or rollback.
- `RollbackIncomplete` now has a way out: Settings > Updates shows **Retry rollback**, which launches the rollback helper, and **I restored manually**, which removes the journal while keeping the backup. The refused-update message points to those actions.
- Rollback no longer requires `TorrServe.Windows.exe` to exist in the install directory, so a missing or antivirus-removed executable can be restored from its backup. `Apply` still requires the executable.
- A stale `Pending` journal with a free mutex is cleaned up after one minute; a recent pending journal is preserved and startup exits so it cannot interfere with a helper that is still starting.
- The update journal records `HelperDirectory`; journals without it create a fresh helper runtime copy from the current install before rollback.

### Known Limitations
- The update helper is copied from the installed build. When updating from Beta 4.1 or earlier, the first update still uses that older helper, so the Beta 4.2 helper-based recovery and rollback handling take effect for updates initiated after Beta 4.2 is installed.
- Automated Debug and Release tests pass (925/925 each). The Windows runtime checks covered helper-based rollback, startup exit while the helper lock is held and rollback with a missing executable using synthetic update state; a live self-update between published GitHub releases was not exercised for Beta 4.2.

## [1.0.0-beta.4.1] - 2026-12-29

### Fixed
- Application self-update rollback now records incomplete recovery as `RollbackIncomplete` instead of `RolledBack`. The backup and apply journal stay on disk after application restarts, the invalid-journal rollback path preserves them, and unknown persisted phases are no longer cleaned as if no files were replaced.
- Starting a new application update is refused while an incomplete rollback backup exists, so the new schedule cannot overwrite the preserved journal or backup. The status message reports that recovery was incomplete and includes the backup path.
- The update helper now holds a per-updates-directory named mutex from before it waits for the old process to exit through apply, launch confirmation and rollback. Startup recovery skips while the helper owns the lock, treats a pending journal before the helper takes the lock as deferred instead of cleanup, and handles an abandoned helper mutex without blocking recovery.
- Launch confirmation remains available while the helper holds the lock, and normal startup uses a non-blocking lock attempt so the helper can launch the new version, wait for confirmation and relaunch the old version after rollback without a deadlock.

### Known Limitations
- The update helper is copied from the installed build. When updating from Beta 4 or earlier, the first update still uses that older helper, so the Beta 4.1 helper lock and rollback handling take effect for updates initiated after Beta 4.1 is installed.
- Automated Debug and Release tests pass (911/911 each). A live self-update between published GitHub releases was not exercised for Beta 4.1.

## [1.0.0-beta.4] - 2026-12-29

### Changed
- Breaking storage change (Clean Break): Beta 4 stores settings, TorrServer data, library metadata, offline queue/checkpoint/history, downloads and caches under `%LOCALAPPDATA%\TorrServe NT`. Beta 4 does not read, migrate, copy or delete Beta 1/2/3 data in `%LOCALAPPDATA%\TorrServe` or `%LOCALAPPDATA%\TorrServe Silicon`; those folders remain untouched.
- Updated runtime identifiers to `TorrServeNT` for the single-instance key and startup Run value, `TorrServeNT.MagnetTorrent` for the shell handler ProgID, and `TorrServeNT/2.8 (Windows; native torrent search)` / `TorrServeNT-Windows` for HTTP User-Agent strings.
- Manual transfer guidance now separates optional format-compatible copies (`library-metadata.json`, a TorrServer executable, completed media files) from unsupported offline state, partial downloads and the old TorrServer data root.
- README, release provenance, changelog and the new storage ADR describe the new paths, backup steps, manual cleanup, Beta 3 rollback and coexistence limits.

### Added
- Centralized Clean Break path resolution in `StoragePaths` and shared identity constants in `AppIdentity`.
- Ownership-checked startup and shell handler cleanup. Cleanup removes only entries verified to target the current TorrServe NT executable; legacy Beta 3 entries and Windows `UserChoice` are never modified, and unverifiable entries are preserved with a warning.
- Clean Break tests for storage paths, synthetic legacy sentinel isolation, identity constants, command/executable ownership parsing, clean-profile DPAPI round-trip and default/external download paths (40 new tests).
- PM-006 application self-update and What's New for the portable ZIP distribution under Settings → Updates: manual version check against the official GitHub Releases API (fixed HTTPS endpoint, host allowlist, manual redirects capped at 5, 15 s timeout, 2 MiB response cap, no user-configurable feed), stable/prerelease channel policy (prereleases only for prerelease builds, no downgrades), release notes and current/available version display.
- Update download verifies the release `.sha256` asset (64-hex SHA-256, archive-name match) and cross-checks the GitHub asset `sha256:` digest when present, before extracting anything. Archives must stay under the single `TorrServe-NT-<version>-win-x64/` prefix, reject traversal, backslashes, drive/colons, duplicate entries, symlinks, empty archives, forbidden extensions (`.pdb`, `.pfx`, `.p12`, `.key`, `.db`, `.env*`) and oversize expansion, require the release workflow's required-file list, and validate the staged executable is a Windows x64 PE whose ProductVersion matches the release without executing it.
- Exit-helper apply model: staged files live under `%LOCALAPPDATA%\TorrServe NT\Updates\staging`, the narrow helper runtime is copied to `Updates\helper\<nonce>`, and files are replaced only after the app exits. A journaled per-file backup enables rollback on copy/verification failure, a missing launch confirmation (30 s), or an interrupted update detected on the next start; the old version is relaunched on rollback. Non-writable install folders and Scoop-managed installations (path or `SCOOP`/`SCOOP_GLOBAL`) fail safely without touching files.
- What's New panel and acknowledgement stored in the new settings key `AppUpdate.WhatsNewAcknowledgedVersion`; notes are rendered as plain selectable text (no Markdown/HTML), shown once per installed version, and never block startup.
- PM-006 tests for semantic version parsing and prerelease ordering, feed selection/channel policy, URI allowlist, Scoop detection, checksum parsing, asset digest cross-check, bounded downloads, interrupted downloads, ZIP validation rejection cases, install validation, backup/rollback/recovery state machine, helper launch arguments, What's New gating and acknowledgement.
- README Upgrade section, release notes and English/Russian/Chinese resource strings for application self-update, Scoop guidance, rollback and the unsigned-build trust limitation; obsolete `SettingsPage.Updates.SiliconUpdates.*` placeholder keys removed.
- PM-016 local rolling backend log at `%LOCALAPPDATA%\TorrServe NT\Logs\backend.log`: human-readable timestamp/level/category/message lines, active file capped at 1 MiB with up to three rotated archives (`backend.1.log`–`backend.3.log`), single background writer, sanitized single-line fields and contained write failures. Wired into startup, TorrServer process management, offline downloads, metadata, image cache, TMDB transport, translation and application self-update paths.
- PM-036/037/109 Jackett hardening: configured-origin scoping for Jackett-sourced download URLs, redirects and magnet rules with credential redaction; a strict bounded bencode parser/validator replacing heuristic checks (malformed/unsafe torrents rejected, v2/hybrid rejected as unsupported); typed `TorrentAddError` categories and stage diagnostics. PM-035 public automatic Jackett mode remains excluded.
- PM-063/064 M3U playlists and player filtering: Full Playlist and From Furthest Viewed generation into per-launch `.m3u8` files under the user temp folder (UTF-8, sanitized titles, atomic write, 7-day pruning of own files; a launched playlist stays available to the player and is pruned later), launch from the Library through the existing explicit-player allowlist, playlist-capable player filtering that keeps MPC-BE as default, and localized labels (en-US/ru-RU/zh-CN).
- PM-022/023 TorrServer update scheduler and downgrade: 6-hour periodic check plus launch and activation triggers with single-flight and dedupe, persisted `AutoUpdateTorrServer`, failed-version suppression, manual check/install, downgrade list with explicit confirmation, session-only downgrade test mode that pauses automatic updates, health-checked install/downgrade with restore of the previous binary and sidebar update notice.

### Fixed
- Shell handler registration now writes the owned `TorrServeNT.MagnetTorrent` ProgID and per-user capabilities instead of the path-derived WinAppSDK ProgID, so it no longer collides with legacy Beta 3 entries. Launch activations read the redirected command line so magnet links and `.torrent` files still reach the running instance.
- Settings categories now use stable IDs instead of positional indices; tray, sidebar and update-notice deep links target IDs, a fresh Settings page lands on General, and Diagnostics & Maintenance stays in Server (Catalog remains reserved and hidden).
- Settings sidebar search indexes the rendered rows instead of a second hardcoded label list, folds case and diacritics for en-US/ru-RU/zh-CN, ranks exact then prefix matches, reveals/expands/focuses the matched row, and shows a localized no-results state.
- Speed display unit (Automatic, MB/s, Mbit/s) is persisted under `SpeedDisplayUnit` and applied consistently to the sidebar/TorrServer status, library rows/cards/detail and tray readouts.
- The Keyboard settings reference is generated from the same shared shortcut model that registers the accelerators and matches bare keys; all wired navigation, Library, Search, refresh, removal and view-mode shortcuts are unchanged, and no unwired shortcut is listed.
- Tray popover placement now fits the display work area on narrow and high-DPI displays by shrinking its DIP width and clamping the window rect and arrow tip inside the screen margins.
- Uninstall cleanup is available as `TorrServe.Windows.exe --cleanup-integration` and **Settings → General → Uninstall cleanup** (inline two-step confirmation). It removes only ownership-verified Beta 4 startup/handler entries, preserves foreign and legacy Beta 3 entries and Windows `UserChoice`, and never deletes settings, library data, downloads or logs.
- Visual gap pass: sidebar update notice badge/version typography, Search result detail poster radius and film-stack glyph, display-mode picker segment geometry/fill, and the Settings page-header divider rule.
- Added English, Russian and Chinese resource strings for the "Choose TorrServer" status, speed unit, settings search empty state, uninstall cleanup, transfer/download feedback and the UI polish pass.
- Persisted `AutoUpdateTorrServer` is now loaded before the TorrServer update scheduler starts (and by the first check if it has not been loaded yet), so launch, activation and periodic checks honor the stored setting instead of the in-memory default; missing, wrong-type or corrupt settings fall back to automatic updates off (RR-005).
- Enabling `AutoUpdateTorrServer` now re-runs the shared update-check policy instead of installing a cached update directly, so downgrade test mode, an active downgrade and active TorrServer tasks are not bypassed. Manual install in test mode remains an explicit user action, and the session-only test mode resets on restart (RR-006).
- Application shutdown now stops the update scheduler and cancels/waits (bounded) for in-flight update or downgrade work before stopping TorrServer. The scheduler rejects new triggers after stop and cancels an in-flight check; an interrupted install or downgrade restores the previous executable and keeps the stored path consistent without writing a damaged update journal (RR-007).
- The TorrServer status view model now follows executable path changes, so an update, downgrade or rollback in the same session is reflected without opening Settings or the tray and the next manual start uses the current binary (RR-008).
- TorrServer update progress is coalesced before it reaches the UI, the status view model caches its brushes and raises only changed properties, and the tray popover refreshes only when visible through a single coalesced owner, so large download/install updates no longer starve the UI thread (S2-DEF-01).
- A launched playlist file is no longer deleted immediately after the player process starts; it stays on disk for the player to open and is cleaned up by the 7-day pruning of app-owned playlist files (RR-015).
- UI polish for the six reported regressions: the sidebar shows "Choose TorrServer" (localized) and the Server card offers "Download latest TorrServer" when no executable is selected, with Start enabled as soon as a binary is chosen; the system tray popover re-measures its height when the download footer appears or disappears; Diagnostics & Maintenance returns to the Server settings body and the separate Developer category is removed; the Default app handler buttons share equal widths; Settings row icons, labels and nested sections align on one label column; the Settings category search field centers its text and placeholder vertically; and the per-file download button uses a neutral low-contrast chip matching the macOS `.bordered` small button instead of a bright bordered button.

### Known Limitations
- Settings notification rows keep the existing 16 DIP trailing minimum instead of the optional 20 DIP parity value (V-41 accepted).
- Dark theme and High Contrast palettes for the restyled per-file download button and its disabled state are defined in the control resources but were not exercised at runtime; the six UI polish fixes were accepted on the local interactive desktop because VM UAT was unavailable.
- A Scoop post-uninstall hook is not part of this repository; the external bucket manifest was not modified. Run `TorrServe.Windows.exe --cleanup-integration` before `scoop uninstall torrserve-nt`.
- No automatic migration or import from Beta 1/2/3. Old data is not visible in Beta 4; rolling back requires Beta 3.
- Offline queue/checkpoint/history, `.torrserve-part` files and the old TorrServer data root are not transferable.
- Old Beta 3 `TorrServeSilicon` startup and handler entries are not removed automatically.
- **Application self-update:** portable ZIP installations only; Scoop-managed installs are detected and refused so Scoop keeps ownership. Builds are unsigned: the release SHA-256 checksum and GitHub asset digest detect download corruption or in-transit tampering but are not independent publisher authentication. Automated tests cover download, verification, ZIP validation, apply/rollback/recovery and What's New gating; a live update between published GitHub releases was not exercised for Beta 4. Application self-update checks are manual and never run at startup; TorrServer engine updates run on launch, activation and the 6-hour schedule when `AutoUpdateTorrServer` is enabled.
- **Offline download content integrity (R-25, `UPSTREAM_LIMITATION / OUT_OF_SCOPE`):** the confirmed TorrServer MatriX.153 disk-cache defect can leave piece files marked complete with zero-filled content (H1, with residual H2). It is an upstream limitation, not a Beta 4 release blocker; TorrServe NT does not fix it or modify/redistribute TorrServer. The A0 strict client-side check covers only piece-aligned, metadata-backed files (8 of 24 fixtures Verified); files that remain Unverified still reach Completed with Watch and Reveal enabled. H1/H2 are not fixed and full torrent integrity is not guaranteed. Do not treat Beta 4 offline downloads as integrity-verified.
- **Media Catalog:** Phase 10 is deferred to Beta 5. Beta 4 contains no Media Catalog code or UI; the `Catalog` settings category exists only as a hidden reserved ID.
- **Runtime verification:** automated Debug and Release tests pass (899/899 each). Attended VM UAT covered the core user-facing workflows (Clean Break/activation/registry, backend log, Jackett loopback search and cross-origin rejection, playlists, updates/downgrade/in-flight shutdown, Settings/UX, High Contrast and zh-CN); the final UI polish pass was accepted on a local interactive desktop. Controlled-fault, release-cycle and edge scenarios remain deferred to Beta 5.
- The application remains unsigned.

## [1.0.0-beta.3] — 2026-12-28

### Added
- Compatibility with the JSON results endpoint of Jackett-compatible search APIs when the Torznab endpoint is disabled, unavailable, or uses a different authentication policy.
- Regression coverage for Jackett-compatible endpoint resolution, JSON fallback, HTTP status diagnostics, HTML and Cloudflare response detection, redirects, timeouts, anonymous access, API key forwarding, and key redaction (58 new tests).

### Improved
- Jackett-compatible URL resolution now accepts base addresses with or without a trailing slash, reverse-proxy paths, full Torznab or JSON endpoint URLs, and custom non-API query parameters without duplicating API paths.
- External search source connection checks now validate the actual API response instead of accepting any HTTP 200 response, with clearer diagnostics for HTTP 401/403/404/429/5xx, HTML or Cloudflare challenge pages, TLS failures, DNS failures, timeouts, and cross-origin redirects.
- Anonymous access and API key handling: an entered API key remains available and is sent when configured, even when unauthenticated access is also allowed; the API key field is no longer disabled by the anonymous-access toggle.
- Search page: the Search button now uses the accent Primary Action style in light and dark themes while preserving its size, position, corner radius, and disabled, hover, pressed, and keyboard-focus states.
- Search page: both Empty State columns now share the same title and body typography, colors, size, weight, and line height while keeping the title/body hierarchy, icons, layout, texts, and localization.

### Fixed
- Fixed endpoint resolution and request construction for Jackett-compatible servers when the configured address already contains an API path, has a trailing slash, or includes a query string.
- Fixed verification of search source connections that returned HTTP 200 with an HTML page or a malformed JSON payload without a `Results` array.
- Fixed unauthenticated-access handling discarding a saved or entered API key.
- Fixed the Search Empty State title color and size mismatch between the left query column and the right release-details column.

### Known Limitations
- External metadata providers may be inaccessible or unreliable in some regions, including Russia, China, and Iran, due to regional restrictions, network filtering, or provider-side limitations. An API key does not bypass network-level restrictions.
- Built-in metadata keys are obfuscated to deter casual inspection; obfuscation is not cryptographic protection.
- External search sources (built-in providers and optional Jackett-compatible servers) depend on the availability, format, and policies of the configured server or provider.
- Library layout clipping remains at the smallest tested window size (520×720 DIP).
- In-app application self-update, macOS settings migration, and mpv-specific integration are not included.
- TorrServer is required separately and is not bundled.
- The application is unsigned, so Windows SmartScreen warnings may appear.

## [1.0.0-beta.2] — 2026-12-28

### Added
- Built-in metadata provider keys for Kinopoisk, OMDb, and TMDB, used automatically when no personal key is configured and stored in obfuscated form in the application binary.
- Settings now show personal key cards for all three keyed metadata providers regardless of the previous key mode, while keeping personal keys stored locally with Windows DPAPI.
- Regression coverage for metadata key precedence, legacy settings compatibility, secret scanning, and Kinopoisk request paths.

### Improved
- Personal metadata API keys now take precedence over built-in keys; an empty, missing, or cleared personal key falls back to the built-in key.
- Legacy Beta 1 `metadata.apiKeyMode` settings are ignored without modifying or migrating existing `settings.json` files.
- Configured key state is refreshed at startup for TMDB, OMDb, and Kinopoisk.
- Library detail posters now use the same 12 DIP rounded corners as the macOS reference instead of painting square corners over the placeholder.
- Tray widget rows now have rounded selection highlights for pointer-over, pressed, and disabled states, with a visible keyboard focus ring and an unchanged widget size.
- Installation and build documentation now covers ZIP, Scoop, and source builds, and the README documents the built-in metadata keys and regional metadata availability limits.

### Fixed
- Kinopoisk search and details requests no longer duplicate the `/api/v2.2/` path prefix.
- Release packaging no longer includes the empty `publish/` directory in the ZIP, and the archive is validated for required files, missing PDBs, and empty directories.
- GitHub Actions workflows use current Action runtimes (`setup-dotnet@v6`, `upload-artifact@v7`), removing Node.js 20 deprecation warnings.

### Known Limitations
- External metadata providers may be inaccessible or unreliable in some regions, including Russia, China, and Iran, due to regional restrictions, network filtering, or provider-side limitations. An API key does not bypass network-level restrictions.
- Built-in metadata keys are obfuscated to deter casual inspection; obfuscation is not cryptographic protection.
- Library layout clipping remains at the smallest tested window size (520×720 DIP).
- In-app application self-update, macOS settings migration, and mpv-specific integration are not included.
- TorrServer is required separately and is not bundled.
- The application is unsigned, so Windows SmartScreen warnings may appear.

## [1.0.0-beta.1] — 2026-12-27

### Added
- Initial public Beta 1 of the Windows 11 x64 port based on TorrServe-Silicon workflows.
- TorrServer lifecycle management and updates, Library, Search, metadata providers, playback launching, offline downloads, legacy history compatibility, English/Russian/Chinese interface languages, optional system tray, and no telemetry.

### Known Limitations
- Unsigned build, external TorrServer executable required, no in-app application self-update, no macOS settings migration, and no mpv integration.
