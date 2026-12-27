using System;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

/// <summary>
/// Port of macOS <c>OverviewTranslationPolicy.shouldTranslate</c>
/// (LocalizedOverviewText.swift:5-26): translate only in Automatic mode,
/// only with the Russian UI, only OMDb / AniList overviews, and only when the
/// text does not already read as Russian.
/// </summary>
public static class OverviewTranslationPolicy
{
    public static bool ShouldTranslate(
        string? text,
        MetadataProvider? provider,
        string? uiLanguage,
        OverviewTranslationMode mode)
    {
        if (mode != OverviewTranslationMode.Automatic) return false;
        if (!string.Equals(uiLanguage, "ru-RU", StringComparison.OrdinalIgnoreCase)) return false;
        if (provider != MetadataProvider.Omdb && provider != MetadataProvider.Anilist) return false;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var cyrillic = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x0400 && ch <= 0x04FF && ++cyrillic >= 3) return false;
        }
        return true;
    }
}
