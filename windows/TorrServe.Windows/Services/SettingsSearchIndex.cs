using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TorrServe.Windows.Settings;

namespace TorrServe.Windows.Services;

/// <summary>
/// PM-010: one indexed settings row. Entries are produced from the rendered
/// settings tree at runtime; this is not a second hardcoded catalogue.
/// Mirrors macOS SettingsSearchEntry (SettingsSearchIndex.swift:4-18).
/// </summary>
public sealed record SettingsSearchEntry(
    SettingsCategoryId CategoryId,
    string CategoryName,
    string Group,
    string Title,
    string Description,
    bool IsGroup,
    object? Target = null);

/// <summary>
/// PM-010: case- and diacritic-insensitive settings search with exact/prefix
/// ranking, mirroring SettingsSearchIndex (SettingsSearchIndex.swift:30-53)
/// and matching title, group and description so localized labels resolve in
/// en-US, ru-RU and zh-CN.
/// </summary>
public static class SettingsSearchIndex
{
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var lowered = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(lowered.Length);
        foreach (var ch in lowered)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(ch);
            }
        }
        return builder.ToString();
    }

    public static IReadOnlyList<SettingsSearchEntry> Search(
        string? query,
        IEnumerable<SettingsSearchEntry> entries)
    {
        var words = Normalize(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return Array.Empty<SettingsSearchEntry>();
        var phrase = string.Join(" ", words);

        var seen = new HashSet<(SettingsCategoryId, string, string)>();
        var matches = new List<(SettingsSearchEntry Entry, string Title)>();
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Title)) continue;
            // A one-row group repeats its heading; the group entry is already a destination.
            if (string.Equals(entry.Group, entry.Title, StringComparison.Ordinal)) continue;

            var title = Normalize(entry.Title);
            var haystack = title + " " + Normalize(entry.Group) + " " + Normalize(entry.Description);
            var allWordsMatch = true;
            foreach (var word in words)
            {
                if (!haystack.Contains(word, StringComparison.Ordinal))
                {
                    allWordsMatch = false;
                    break;
                }
            }
            if (!allWordsMatch) continue;
            if (!seen.Add((entry.CategoryId, entry.Group, entry.Title))) continue;
            matches.Add((entry, title));
        }

        matches.Sort((left, right) =>
        {
            var leftExact = left.Title == phrase;
            var rightExact = right.Title == phrase;
            if (leftExact != rightExact) return leftExact ? -1 : 1;
            var leftPrefix = left.Title.StartsWith(phrase, StringComparison.Ordinal);
            var rightPrefix = right.Title.StartsWith(phrase, StringComparison.Ordinal);
            if (leftPrefix != rightPrefix) return leftPrefix ? -1 : 1;
            var category = ((int)left.Entry.CategoryId).CompareTo((int)right.Entry.CategoryId);
            if (category != 0) return category;
            var group = string.CompareOrdinal(left.Entry.Group, right.Entry.Group);
            if (group != 0) return group;
            return string.CompareOrdinal(left.Title, right.Title);
        });

        var results = new SettingsSearchEntry[matches.Count];
        for (var index = 0; index < matches.Count; index++) results[index] = matches[index].Entry;
        return results;
    }
}
