using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TorrServe.Windows.ViewModels;

// V-15: one row in the Server "Playback apps" card. Built by SettingsPage
// from the same PlayerSettings read and KnownPlayers probe as the Playback
// picker, so this type carries display state only - no persistence and no
// player detection of its own.
public sealed class ServerPlayerRow
{
    public ServerPlayerRow(
        string label,
        string mode,
        string? path,
        string glyph,
        string statusText,
        string trailingGlyph,
        bool isPreferred,
        bool showDivider)
    {
        Label = label;
        Mode = mode;
        Path = path;
        Glyph = glyph;
        StatusText = statusText;
        TrailingGlyph = trailingGlyph;
        IsPreferred = isPreferred;
        ShowDivider = showDivider;
    }

    public string Label { get; }

    // PlayerSettings.ModeSystem or PlayerSettings.ModePath; Path is set for
    // ModePath rows only.
    public string Mode { get; }

    public string? Path { get; }

    public string Glyph { get; }

    public string StatusText { get; }

    public string TrailingGlyph { get; }

    public bool IsPreferred { get; }

    public bool ShowDivider { get; }

    public string AutomationName => IsPreferred
        ? Localization.Loc.Format("ServerPlayer.DefaultSuffix", "{0}, default player", Label)
        : Localization.Loc.Format("ServerPlayer.MakeDefault", "Make {0} the default player", Label);

    public Visibility DividerVisibility =>
        ShowDivider ? Visibility.Visible : Visibility.Collapsed;

    // Same lazy lookup shape as SettingsViewModel.SafeBrush: the theme
    // dictionaries may not be populated when the row is constructed.
    public Brush ForegroundBrush => IsPreferred
        ? Resolve("SystemFillColorSuccessBrush")
        : Resolve("TextFillColorSecondaryBrush");

    private static Brush Resolve(string key)
    {
        try
        {
            var app = Application.Current;
            if (app?.Resources.TryGetValue(key, out var value) == true
                && value is Brush brush)
            {
                return brush;
            }
            if (app is not null
                && app.Resources.TryGetValue("TextFillColorSecondaryBrush", out var fallback) == true
                && fallback is Brush fallbackBrush)
            {
                return fallbackBrush;
            }
        }
        catch { }
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }
}
