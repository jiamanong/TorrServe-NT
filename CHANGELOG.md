# Changelog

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
