using System;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

/// <summary>
/// Reads provider API keys from <see cref="ICredentialStore"/> (DPAPI-encrypted
/// per-provider ciphertext blobs in <c>%LOCALAPPDATA%\TorrServe NT\settings.json</c>
/// under keys <c>metadata.apiKey.&lt;provider&gt;</c>) and returns a
/// <see cref="MetadataProviderConfiguration"/> for the configured providers.
/// Re-reads on every call (no caching) so a Save in Settings is picked up by
/// the resolver on the next torrent refresh.
/// <para>
/// Beta 2 precedence: personal key &gt; built-in key &gt; no key. A personal key
/// is used when it is present and non-whitespace; otherwise the embedded
/// built-in key is used; when neither exists the provider resolves to null and
/// is skipped by the resolver. AniList has no key and bypasses key selection.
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

    public AppSettingsMetadataConfigurationProvider(
        ICredentialStore credentials,
        IBuiltInMetadataKeys builtInKeys)
    {
        _credentials = credentials;
        _builtInKeys = builtInKeys;
    }

    public ValueTask<MetadataProviderConfiguration?> GetConfigurationAsync(
        MetadataProvider provider,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return provider switch
        {
            MetadataProvider.Tmdb => ResolveAsync(
                provider,
                TorrServe.Windows.Settings.TmdbSettings.Key,
                TmdbBaseUri,
                cancellationToken),
            MetadataProvider.Omdb => ResolveAsync(
                provider,
                TorrServe.Windows.Settings.OmdbSettings.Key,
                OmdbBaseUri,
                cancellationToken),
            MetadataProvider.Kinopoisk => ResolveAsync(
                provider,
                TorrServe.Windows.Settings.KinopoiskSettings.Key,
                KinopoiskBaseUri,
                cancellationToken),
            // AniList is keyless; key selection does not apply.
            MetadataProvider.Anilist => new ValueTask<MetadataProviderConfiguration?>(
                new MetadataProviderConfiguration(AniListBaseUri, string.Empty)),
            _ => new ValueTask<MetadataProviderConfiguration?>((MetadataProviderConfiguration?)null),
        };
    }

    private async ValueTask<MetadataProviderConfiguration?> ResolveAsync(
        MetadataProvider provider,
        string dpapiKey,
        Uri baseUri,
        CancellationToken cancellationToken)
    {
        var userKey = await _credentials.GetSecretAsync(dpapiKey, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(userKey))
        {
            return new MetadataProviderConfiguration(baseUri, userKey);
        }
        var builtInKey = _builtInKeys.GetApiKey(provider);
        return string.IsNullOrWhiteSpace(builtInKey)
            ? null
            : new MetadataProviderConfiguration(baseUri, builtInKey);
    }
}
