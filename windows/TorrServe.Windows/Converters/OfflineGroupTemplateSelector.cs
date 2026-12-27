using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Converters;

/// <summary>
/// S-F.5: picks the detail <see cref="DataTemplate"/> for the per-group
/// <see cref="ContentControl"/> on the Offline page. The detail pane is
/// the same rf12.3 master/detail content for every mode (poster + title
/// + files list + Remove-group toolbar); only the GALLERY changes
/// between Compact / Posters / Cards (those templates live on the
/// GridView / ItemsControl in OfflinePage.xaml, not on the detail
/// ContentControl). Returns <c>null</c> for null content so the existing
/// <c>DetailVisibility</c> placeholder stays visible. Defined as a
/// <see cref="DataTemplateSelector"/> rather than a plain
/// <c>ContentTemplate</c> so the per-mode gallery cells can stay
/// swappable in a future task without touching this file.
/// </summary>
public sealed class OfflineGroupTemplateSelector : DataTemplateSelector
{
    public DataTemplate? CompactTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
    {
        if (item is null) return null;
        return CompactTemplate;
    }
}
