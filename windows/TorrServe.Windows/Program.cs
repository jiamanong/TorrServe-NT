using System;
using TorrServe.Windows.AppLifecycle;

namespace TorrServe.Windows;

// V-08 UAT: custom entry point (DISABLE_XAML_GENERATED_MAIN in the csproj) so
// the interface language is applied before Application.Start builds the XAML
// resource context. W11-rf1: language now comes from the persisted
// AppLanguage setting; TORRSERVE_UI_LANGUAGE stays as a probe override.
internal static class Program
{
    internal const string InstanceKey = "TorrServeSilicon";

    /// <summary>
    /// W07.4 / F-01: the AppInstance registered for <see cref="InstanceKey"/>
    /// by the primary-process gate in <see cref="Main"/>. App.OnLaunched
    /// subscribes its Activated handler to this instance.
    /// </summary>
    internal static Microsoft.Windows.AppLifecycle.AppInstance? KeyInstance { get; private set; }

    /// <summary>
    /// Window acrylic slice: --solid-background forces the solid SurfaceWindowBrush
    /// layer and skips DesktopAcrylicBackdrop (A/B verification and escape hatch).
    /// </summary>
    public static bool SolidBackground { get; private set; }

    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // W07.4 / F-01: single-instance gate. Runs before any settings read,
        // store construction or DI composition so a second launch only hands
        // its activation payload to the primary instance and exits — it never
        // touches settings.json.tmp, metadata caches, the offline queue or a
        // .torrserve-part file.
        Microsoft.Windows.AppLifecycle.AppInstance? keyInstance = null;
        SingleInstanceStartup.Run(
            claimPrimaryKey: () =>
            {
                keyInstance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(InstanceKey);
                KeyInstance = keyInstance;
                return keyInstance.IsCurrent;
            },
            redirectActivation: () =>
            {
                // W07.4 build-fix: RedirectActivationToAsync expects the
                // WinAppSDK AppActivationArguments, NOT the WinUI
                // LaunchActivatedEventArgs that OnLaunched receives. Read the
                // current instance's activated args (same payload, same kind,
                // same Data) via AppInstance.GetCurrent().GetActivatedEventArgs()
                // — the documented WinAppSDK 1.x/2.x entry point for both
                // packaged and unpackaged apps. Without this conversion the
                // compile fails with CS1503 (LaunchActivatedEventArgs ->
                // AppActivationArguments); with it the redirected payload
                // matches the LaunchActivatedEventArgs that App.OnLaunched
                // received for cold launch.
                var redirectedArgs = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
                keyInstance!.RedirectActivationToAsync(redirectedArgs).AsTask().GetAwaiter().GetResult();
            },
            terminate: () =>
            {
                // WinUI 3 has no Application.Exit before the first window is
                // shown (see microsoft/WindowsAppSDK discussion #3278), so
                // terminate the process directly. RedirectActivationToAsync
                // already finished the synchronous handshake, so no payload
                // is in flight.
                Environment.Exit(0);
            },
            startup: () => StartPrimary(args));
    }

    private static void StartPrimary(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--solid-background", StringComparison.OrdinalIgnoreCase))
            {
                SolidBackground = true;
            }
        }
        var probeOverride = Environment.GetEnvironmentVariable("TORRSERVE_UI_LANGUAGE");
        var preference = string.IsNullOrWhiteSpace(probeOverride)
            ? TorrServe.Windows.Settings.AppLanguageSettings.LoadPreference(
                new TorrServe.Windows.Settings.JsonAppSettingsStore())
            : probeOverride;
        TorrServe.Windows.Settings.AppLanguageSettings.Apply(preference);
        Microsoft.UI.Xaml.Application.Start(p =>
        {
            var context = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }
}
