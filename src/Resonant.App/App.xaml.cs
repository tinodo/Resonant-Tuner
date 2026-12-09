using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;

namespace Resonant.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        var arguments = Environment.GetCommandLineArgs();
        var languageIndex = Array.IndexOf(arguments, "--language");
        if (languageIndex >= 0 && languageIndex + 1 < arguments.Length)
        {
            try
            {
                var culture = CultureInfo.GetCultureInfo(arguments[languageIndex + 1]);
                CultureInfo.CurrentUICulture = culture;
                CultureInfo.DefaultThreadCurrentUICulture = culture;
                CultureInfo.CurrentCulture = culture;
                CultureInfo.DefaultThreadCurrentCulture = culture;
            }
            catch (CultureNotFoundException)
            {
            }
        }

        AppCulture.CaptureSystem();

        UnhandledException += (_, args) =>
        {
            Debug.WriteLine(args.Exception?.ToString());
            Console.Error.WriteLine(args.Exception?.ToString());
            if (Debugger.IsAttached)
            {
                Debugger.Break();
            }

            // Survivable XAML errors are shown in the message bar and the app carries on. This does not cover async void,
            // timer ticks or posted work: those end the process on the dispatcher first, so they are guarded where they start
            // (ContainedSynchronizationContext, AppErrors.Guard, DispatcherQueueDispatcher).
            args.Handled = AppErrors.TryHandle(args.Exception);
        };
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Before anything starts an async void method: the context in force then is the one such a method rethrows on.
        ContainedSynchronizationContext.InstallOnCurrentThread();
        _window = new MainWindow();
        _window.Activate();
    }
}
