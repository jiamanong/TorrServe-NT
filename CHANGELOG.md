# Changelog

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
