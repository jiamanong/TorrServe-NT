using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Persists the metadata preferences the Library VM reads on every snapshot:
/// the source mode, the combined lookup order, the preferred metadata
/// language (currently en-US or ru-RU) and the AniList on/off toggle.
/// Mirrors the Swift <c>MetadataProviderSettings</c> contract
/// (<c>MetadataSettingsStore.swift:59-92</c>): source mode and lookup order
/// are read through <see cref="GetResolutionProvidersAsync"/>, which applies
/// the same <c>resolutionOrder</c> / <c>normalizedOrder</c> rules the macOS
/// settings struct uses.
/// <para>
/// Per-provider API keys live in <see cref="DpapiCredentialStore"/> via
/// <see cref="TmdbSettings"/>, <see cref="OmdbSettings"/>, and
/// <see cref="KinopoiskSettings"/>. <c>metadata.apiKeyMode</c> selects
/// exclusive semantics (mirrors macOS <c>MetadataSettingsStore.effectiveAPIKey</c>):
/// built-in uses only the compiled-in keys, custom uses only DPAPI keys.
/// <c>metadata.overviewTranslationMode</c> mirrors macOS
/// <c>overviewTranslationMode</c> (automatic vs original).
/// </para>
/// </summary>
public static class MetadataSettings
{
    public const string LanguageKey = "metadata.language";
    public const string AniListEnabledKey = "metadata.aniListEnabled";
    public const string SourceModeKey = "metadata.sourceMode";
    public const string ProviderOrderKey = "metadata.providerOrder";
    public const string ApiKeyModeKey = "metadata.apiKeyMode";
    public const string OverviewTranslationModeKey = "metadata.overviewTranslationMode";

    public const string DefaultLanguage = "en-US";
    public const bool DefaultAniListEnabled = true;
    public const MetadataApiKeyMode DefaultApiKeyMode = MetadataApiKeyMode.BuiltIn;
    public const OverviewTranslationMode DefaultOverviewTranslationMode = OverviewTranslationMode.Automatic;

    // macOS MetadataSettingsStore.swift:225 defaults selectedSource to .tmdb.
    // W09.9 keeps that default: with a built-in or user TMDB key the port
    // behaves exactly like the original, and the mode picker is the way out
    // for users whose only key is OMDb/Kinopoisk.
    public const MetadataSourceMode DefaultSourceMode = MetadataSourceMode.Tmdb;

    /// <summary>
    /// macOS <c>MetadataProvider.lookupOrderProviders</c>
    /// (<c>MetadataModels.swift:26-28</c>) = OMDb, Kinopoisk, TMDB. It is also
    /// the whitelist <c>normalizedOrder</c> filters against, which is why
    /// AniList never appears in a stored order - it runs ahead of the chain
    /// on its own toggle.
    /// </summary>
    public static readonly IReadOnlyList<MetadataProvider> OrderCandidates =
        new[] { MetadataProvider.Omdb, MetadataProvider.Kinopoisk, MetadataProvider.Tmdb };

    public static async ValueTask<string> GetLanguageAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<string>(LanguageKey, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(value) ? DefaultLanguage : value;
    }

    public static ValueTask SetLanguageAsync(IAppSettingsStore store, string language, CancellationToken cancellationToken = default)
    {
        var normalized = string.IsNullOrWhiteSpace(language) ? DefaultLanguage : language.Trim();
        return store.SetAsync(LanguageKey, normalized, cancellationToken);
    }

    public static async ValueTask<bool> GetAniListEnabledAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<bool?>(AniListEnabledKey, cancellationToken).ConfigureAwait(false);
        return value ?? DefaultAniListEnabled;
    }

    public static ValueTask SetAniListEnabledAsync(IAppSettingsStore store, bool enabled, CancellationToken cancellationToken = default)
        => store.SetAsync(AniListEnabledKey, enabled, cancellationToken);

    // W09.9: source mode. Stored as the macOS raw string ("disabled", "omdb",
    // "kinopoisk", "tmdb", "combined") so the two settings files read the same
    // and an unreadable value falls back to the documented default instead of
    // throwing on an enum number.
    public static async ValueTask<MetadataSourceMode> GetSourceModeAsync(
        IAppSettingsStore store, CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<string>(SourceModeKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(value)) return DefaultSourceMode;
        return Enum.TryParse<MetadataSourceMode>(value, ignoreCase: true, out var mode)
            && Enum.IsDefined(mode)
                ? mode
                : DefaultSourceMode;
    }

    public static ValueTask SetSourceModeAsync(
        IAppSettingsStore store, MetadataSourceMode mode, CancellationToken cancellationToken = default)
        => store.SetAsync(SourceModeKey, ModeCode(mode), cancellationToken);

    // W09.9: combined lookup order, normalized on read and write exactly like
    // macOS MetadataProviderSettings.normalizedOrder: unknown/duplicate entries
    // drop out and any missing candidate is appended in the default order, so
    // the stored value is always a permutation of OrderCandidates.
    public static async ValueTask<IReadOnlyList<MetadataProvider>> GetProviderOrderAsync(
        IAppSettingsStore store, CancellationToken cancellationToken = default)
    {
        var stored = await store.GetAsync<List<string>>(ProviderOrderKey, cancellationToken).ConfigureAwait(false);
        var parsed = stored?
            .Select(ParseProviderCode)
            .Where(provider => provider.HasValue)
            .Select(provider => provider!.Value)
            .ToList();
        return NormalizeOrder(parsed);
    }

    public static ValueTask SetProviderOrderAsync(
        IAppSettingsStore store,
        IEnumerable<MetadataProvider>? order,
        CancellationToken cancellationToken = default)
        => store.SetAsync(
            ProviderOrderKey,
            NormalizeOrder(order).Select(ProviderCode).ToList(),
            cancellationToken);

    public static IReadOnlyList<MetadataProvider> NormalizeOrder(IEnumerable<MetadataProvider>? order)
    {
        var seen = new HashSet<MetadataProvider>();
        var result = new List<MetadataProvider>(OrderCandidates.Count);
        if (order is not null)
        {
            foreach (var provider in order)
            {
                if (OrderCandidates.Contains(provider) && seen.Add(provider)) result.Add(provider);
            }
        }
        foreach (var provider in OrderCandidates)
        {
            if (seen.Add(provider)) result.Add(provider);
        }
        return result;
    }

    /// <summary>
    /// macOS <c>MetadataSourceMode.singleProvider</c>
    /// (<c>MetadataModels.swift:61-68</c>): null for Off and Combined.
    /// </summary>
    public static MetadataProvider? SingleProviderFor(MetadataSourceMode mode) => mode switch
    {
        MetadataSourceMode.Omdb => MetadataProvider.Omdb,
        MetadataSourceMode.Kinopoisk => MetadataProvider.Kinopoisk,
        MetadataSourceMode.Tmdb => MetadataProvider.Tmdb,
        _ => null,
    };

    /// <summary>
    /// macOS <c>MetadataProviderSettings.resolutionOrder</c>
    /// (<c>MetadataSettingsStore.swift:80-84</c>): Off resolves nothing, a
    /// single-source mode resolves exactly that provider, Combined resolves
    /// the stored order. The caller still filters by configured API key
    /// (<c>isConfigured</c>) and prepends AniList on its own toggle.
    /// </summary>
    public static async ValueTask<IReadOnlyList<MetadataProvider>> GetResolutionProvidersAsync(
        IAppSettingsStore store, CancellationToken cancellationToken = default)
    {
        var mode = await GetSourceModeAsync(store, cancellationToken).ConfigureAwait(false);
        if (mode == MetadataSourceMode.Disabled) return Array.Empty<MetadataProvider>();
        if (SingleProviderFor(mode) is { } single) return new[] { single };
        return await GetProviderOrderAsync(store, cancellationToken).ConfigureAwait(false);
    }

    // W12: API key mode. Stored as the macOS raw string ("builtIn" / "custom").
    // When the key is absent (existing Windows installs wrote DPAPI keys before
    // this picker existed), any stored custom key keeps the user on Custom so
    // their key is not silently ignored; otherwise the macOS default applies.
    public static async ValueTask<MetadataApiKeyMode> GetApiKeyModeAsync(
        IAppSettingsStore store,
        ICredentialStore credentials,
        CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<string>(ApiKeyModeKey, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(value)
            && Enum.TryParse<MetadataApiKeyMode>(value, ignoreCase: true, out var mode)
            && Enum.IsDefined(mode))
        {
            return mode;
        }
        foreach (var key in new[] { TmdbSettings.Key, OmdbSettings.Key, KinopoiskSettings.Key })
        {
            var secret = await credentials.GetSecretAsync(key, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(secret)) return MetadataApiKeyMode.Custom;
        }
        return DefaultApiKeyMode;
    }

    public static ValueTask SetApiKeyModeAsync(
        IAppSettingsStore store, MetadataApiKeyMode mode, CancellationToken cancellationToken = default)
        => store.SetAsync(ApiKeyModeKey, mode == MetadataApiKeyMode.Custom ? "custom" : "builtIn", cancellationToken);

    public static async ValueTask<OverviewTranslationMode> GetOverviewTranslationModeAsync(
        IAppSettingsStore store, CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<string>(OverviewTranslationModeKey, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(value)
            && Enum.TryParse<OverviewTranslationMode>(value, ignoreCase: true, out var mode)
            && Enum.IsDefined(mode))
        {
            return mode;
        }
        return DefaultOverviewTranslationMode;
    }

    public static ValueTask SetOverviewTranslationModeAsync(
        IAppSettingsStore store, OverviewTranslationMode mode, CancellationToken cancellationToken = default)
        => store.SetAsync(OverviewTranslationModeKey, mode.ToString().ToLowerInvariant(), cancellationToken);

    private static string ModeCode(MetadataSourceMode mode) => mode.ToString().ToLowerInvariant();

    private static string ProviderCode(MetadataProvider provider) => provider.ToString().ToLowerInvariant();

    private static MetadataProvider? ParseProviderCode(string? value)
        => Enum.TryParse<MetadataProvider>(value, ignoreCase: true, out var provider)
            && OrderCandidates.Contains(provider)
                ? provider
                : null;
}
