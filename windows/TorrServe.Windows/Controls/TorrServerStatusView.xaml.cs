using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Controls;

public sealed partial class TorrServerStatusView : UserControl
{
    private readonly TorrServerStatusViewModel _viewModel;

    public TorrServerStatusViewModel ViewModel => _viewModel;

    public TorrServerStatusView()
    {
        _viewModel = App.Services.GetRequiredService<TorrServerStatusViewModel>();
        InitializeComponent();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.RefreshAsync(); }
        catch (System.OperationCanceledException) { }
    }

    // W10.5: dispatch Start vs Stop based on the typed LifecycleKind. The
    // button is bound to CanInteract (IsEnabled), so ExternalRunning / Error
    // paths never reach this handler — but the inner CanStart / CanStop
    // guards are defensive in case the UI races a manager state change.
    private async void OnLifecycleButtonClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var kind = ViewModel.LifecycleKind;
        if (kind == TorrServerLifecycleKind.Stopped && ViewModel.CanStart)
        {
            await ViewModel.StartLifecycleAsync();
        }
        else if (kind == TorrServerLifecycleKind.Running && ViewModel.CanStop)
        {
            await ViewModel.StopLifecycleAsync();
        }
        // ExternalRunning / Error: button is disabled, click is a no-op.
    }
}
