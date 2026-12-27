using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Controls;

public sealed partial class SidebarUpdateNotice : UserControl
{
    private readonly TorrServerStatusViewModel _viewModel;

    public TorrServerStatusViewModel ViewModel => _viewModel;

    public event System.EventHandler? DetailsRequested;

    public SidebarUpdateNotice()
    {
        _viewModel = App.Services.GetRequiredService<TorrServerStatusViewModel>();
        InitializeComponent();
    }

    private void OnDetailsClick(object sender, RoutedEventArgs e)
        => DetailsRequested?.Invoke(this, System.EventArgs.Empty);

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.InstallAvailableUpdateAsync(); }
        catch (System.OperationCanceledException) { }
    }
}
