using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TorrServe.Windows.Controls;
using TorrServe.Windows.Localization;
using TorrServe.Windows.Settings;

namespace TorrServe.Windows.Services;

public sealed record SettingsSearchStyles(
    Style? SectionTitle,
    Style? Row,
    Style? RowLabel,
    Style? RowHeader,
    Style? Caption,
    Style? Description);

/// <summary>
/// PM-010: walks the live Settings bodies (section headings, SettingsToggleRow
/// rows, SettingsRowStyle grids, Expanders and the generated Keyboard rows) and
/// emits one search entry per rendered row. No parallel label list exists.
/// </summary>
public static class SettingsSearchBuilder
{
    public static IReadOnlyList<SettingsSearchEntry> Build(
        IEnumerable<(SettingsCategoryDescriptor Descriptor, Panel Body)> bodies,
        SettingsSearchStyles styles)
    {
        var entries = new List<SettingsSearchEntry>();
        foreach (var (descriptor, body) in bodies)
        {
            var categoryName = Loc.Get(descriptor.TitleKey + ".Text");
            if (string.IsNullOrWhiteSpace(categoryName)) categoryName = descriptor.Id.ToString();
            var group = string.Empty;
            WalkPanel(body, descriptor.Id, categoryName, styles, ref group, entries);
        }
        return entries;
    }

    private static void WalkPanel(
        Panel panel,
        SettingsCategoryId category,
        string categoryName,
        SettingsSearchStyles styles,
        ref string group,
        List<SettingsSearchEntry> entries)
    {
        foreach (var child in panel.Children)
        {
            WalkElement(child, category, categoryName, styles, ref group, entries);
        }
    }

    private static void WalkElement(
        UIElement element,
        SettingsCategoryId category,
        string categoryName,
        SettingsSearchStyles styles,
        ref string group,
        List<SettingsSearchEntry> entries)
    {
        switch (element)
        {
            case TextBlock textBlock when styles.SectionTitle is not null
                && ReferenceEquals(textBlock.Style, styles.SectionTitle):
                var section = textBlock.Text?.Trim();
                if (!string.IsNullOrEmpty(section))
                {
                    group = section;
                    entries.Add(new SettingsSearchEntry(
                        category, categoryName, string.Empty, section, string.Empty,
                        IsGroup: true, Target: textBlock));
                }
                return;

            case SettingsToggleRow toggleRow:
                var header = toggleRow.Header?.Trim();
                if (!string.IsNullOrEmpty(header))
                {
                    entries.Add(new SettingsSearchEntry(
                        category, categoryName, group, header,
                        toggleRow.Description?.Trim() ?? string.Empty,
                        IsGroup: false, Target: toggleRow));
                }
                return;

            case Grid grid when styles.Row is not null
                && ReferenceEquals(grid.Style, styles.Row):
                var (rowTitle, rowDescription) = ExtractRowText(grid, styles);
                if (!string.IsNullOrEmpty(rowTitle))
                {
                    entries.Add(new SettingsSearchEntry(
                        category, categoryName, group, rowTitle, rowDescription,
                        IsGroup: false, Target: grid));
                }
                return;

            case Expander expander:
                var expanderTitle = ExtractHeader(expander.Header);
                if (!string.IsNullOrEmpty(expanderTitle))
                {
                    entries.Add(new SettingsSearchEntry(
                        category, categoryName, group, expanderTitle, string.Empty,
                        IsGroup: false, Target: expander));
                }
                var innerGroup = group;
                if (expander.Content is Panel contentPanel)
                {
                    WalkPanel(contentPanel, category, categoryName, styles, ref innerGroup, entries);
                }
                else if (expander.Content is UIElement contentElement)
                {
                    WalkElement(contentElement, category, categoryName, styles, ref innerGroup, entries);
                }
                return;

            case Panel nestedPanel:
                var nestedGroup = group;
                WalkPanel(nestedPanel, category, categoryName, styles, ref nestedGroup, entries);
                return;

            case Border { Child: UIElement borderChild }:
                var borderGroup = group;
                WalkElement(borderChild, category, categoryName, styles, ref borderGroup, entries);
                return;

            case ScrollViewer { Content: UIElement scrollChild }:
                var scrollGroup = group;
                WalkElement(scrollChild, category, categoryName, styles, ref scrollGroup, entries);
                return;

            case ContentControl { Content: UIElement contentChild }:
                var contentGroup = group;
                WalkElement(contentChild, category, categoryName, styles, ref contentGroup, entries);
                return;
        }
    }

    private static string ExtractHeader(object? header)
    {
        if (header is string text) return text.Trim();
        if (header is not UIElement element) return string.Empty;
        var texts = new List<string>();
        CollectText(element, texts);
        return texts.Count == 0 ? string.Empty : texts[0].Trim();
    }

    private static (string Title, string Description) ExtractRowText(Grid grid, SettingsSearchStyles styles)
    {
        var texts = new List<(string Text, Style? Style)>();
        CollectTextBlocks(grid, texts);
        if (texts.Count == 0) return (string.Empty, string.Empty);

        var titleIndex = texts.FindIndex(item => !string.IsNullOrWhiteSpace(item.Text)
            && ((styles.RowLabel is not null && ReferenceEquals(item.Style, styles.RowLabel))
                || (styles.RowHeader is not null && ReferenceEquals(item.Style, styles.RowHeader))));
        if (titleIndex < 0)
        {
            titleIndex = texts.FindIndex(item => !string.IsNullOrWhiteSpace(item.Text));
        }
        if (titleIndex < 0) return (string.Empty, string.Empty);

        var title = texts[titleIndex].Text.Trim();
        var description = string.Empty;
        for (var index = titleIndex + 1; index < texts.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(texts[index].Text)) continue;
            if ((styles.Caption is not null && ReferenceEquals(texts[index].Style, styles.Caption))
                || (styles.Description is not null && ReferenceEquals(texts[index].Style, styles.Description)))
            {
                description = texts[index].Text.Trim();
                break;
            }
        }
        return (title, description);
    }

    private static void CollectText(UIElement element, List<string> texts)
    {
        if (element is TextBlock textBlock)
        {
            if (!string.IsNullOrWhiteSpace(textBlock.Text)) texts.Add(textBlock.Text);
            return;
        }
        if (element is Panel panel)
        {
            foreach (var child in panel.Children) CollectText(child, texts);
        }
        else if (element is Border { Child: UIElement child }) CollectText(child, texts);
        else if (element is ContentControl { Content: UIElement content }) CollectText(content, texts);
    }

    private static void CollectTextBlocks(UIElement element, List<(string Text, Style? Style)> texts)
    {
        switch (element)
        {
            case TextBlock textBlock:
                texts.Add((textBlock.Text ?? string.Empty, textBlock.Style));
                return;
            case Panel panel:
                foreach (var child in panel.Children) CollectTextBlocks(child, texts);
                return;
            case Border { Child: UIElement borderChild }:
                CollectTextBlocks(borderChild, texts);
                return;
            case ContentControl { Content: UIElement contentChild }:
                CollectTextBlocks(contentChild, texts);
                return;
        }
    }
}
