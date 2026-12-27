using System;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

/// <summary>
/// Reads provider API keys from <see cref="ICredentialStore"/> (DPAPI-encrypted
/// per-provider ciphertext blobs in <c>%LOCALAPPDATA%\TorrServe\settings.json</c>
/// under keys <c>metadata.apiKey.&lt;provider&gt;</c>) and returns a
/// <see cref="MetadataProviderConfiguration"/> for the configured providers.
/// Re-reads on every call (no caching) so a Save in Settings is picked up by
/// the resolver on the next torrent refresh.
/// <para>
/// W09.3 covers TMDB / OMDb / Kinopoisk / AniList. AniList has no API key.
/// Single-provider mode in W09.3 (resolver picks the active provider from
/// the caller; the Settings card stores all four keys for future
/// multi-provider fan-out).
/// </para>
/// <para>
/// W12: exclusive semantics driven by <c>metadata.apiKeyMode</c> (mirrors
/// macOS <c>MetadataSettingsStore.effectiveAPIKey</c>). Built-in uses only
/// the compiled-in <see cref="IBuiltInMetadataKeys"/> value; Custom uses only
/// the DPAPI-encrypted user key. A provider with no key in the active mode
/// resolves to null and is skipped by the resolver. AniList has no key and
/// bypasses the mode switch.
/// </para>
/// </summary>
public sealed class AppSettingsMetadataConfigurationProvider : IMetadataConfigurationProvider
{
    private static readonly Uri TmdbBaseUri = new("https://api.themoviedb.org/3/");
    private static readonly Uri OmdbBaseUri = new("https://www.omdbapi.com/");
    private static readonly Uri KinopoiskBaseUri = new("https://kinopoiskapiunofficial.tech/api/v2.2/");
    private static readonly Uri AniListBaseUri = new("https://graphql.anilist.co");

    private readonly ICredentialStore _credentials;
    private readonly IBuiltInMetadataKeys _builtInKeys;
    private readonly IAppSettingsStore _settings;

    public AppSettingsMetadataConfigurationProvider(
        ICredentialStore credentials,
        IBuiltInMetadataKeys builtInKeys,
        IAppSettingsStore settings)
    {
        _credentials = credentials;
        _builtInKeys = builtInKeys;
        _settings = settings;
    }

    public async ValueTask<MetadataProviderConfiguration?> GetConfigurationAsync(
        MetadataProvider provider,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = await TorrServe.Windows.Settings.MetadataSettings
            .GetApiKeyModeAsync(_settings, _credentials, cancellationToken)
            .ConfigureAwait(false);
        return provider switch
        {
            MetadataProvider.Tmdb => await ResolveAsync(
                provider,
                TorrServe.Windows.Settings.TmdbSettings.Key,
                TmdbBaseUri,
                mode,
                cancellationToken).ConfigureAwait(false),
            MetadataProvider.Omdb => await ResolveAsync(
                provider,
                TorrServe.Windows.Settings.OmdbSettings.Key,
                OmdbBaseUri,
                mode,
                cancellationToken).ConfigureAwait(false),
            MetadataProvider.Kinopoisk => await ResolveAsync(
                provider,
                TorrServe.Windows.Settings.KinopoiskSettings.Key,
                KinopoiskBaseUri,
                mode,
                cancellationToken).ConfigureAwait(false),
            // AniList is keyless; the key mode does not apply.
            MetadataProvider.Anilist => new MetadataProviderConfiguration(AniListBaseUri, string.Empty),
            _ => null,
        };
    }

    private async ValueTask<MetadataProviderConfiguration?> ResolveAsync(
        MetadataProvider provider,
        string dpapiKey,
        Uri baseUri,
        MetadataApiKeyMode mode,
        CancellationToken cancellationToken)
    {
        if (mode == MetadataApiKeyMode.BuiltIn)
        {
            var builtInKey = _builtInKeys.GetApiKey(provider);
            return string.IsNullOrWhiteSpace(builtInKey)
                ? null
                : new MetadataProviderConfiguration(baseUri, builtInKey);
        }
        var userKey = await _credentials.GetSecretAsync(dpapiKey, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(userKey)
            ? null
            : new MetadataProviderConfiguration(baseUri, userKey);
    }
}
