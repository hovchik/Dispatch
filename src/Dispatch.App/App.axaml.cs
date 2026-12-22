using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Dispatch.App.Services;
using Dispatch.App.ViewModels;
using Dispatch.App.Views;
using Dispatch.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Dispatch.App;

public sealed class App : Avalonia.Application
{
    private ServiceProvider? _services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _services = ConfigureServices();
            var viewModel = _services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = viewModel };
            _services.GetRequiredService<ClipboardService>().Attach(window);
            _services.GetRequiredService<DialogService>().Attach(window);
            _services.GetRequiredService<DialogService>().HelpRequested = viewModel.ShowHelp;

            // Last line of defence: surface unexpected UI-thread errors instead of crashing, and keep the
            // stack trace in the crash log so the cause can still be found afterwards.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                CrashLog.Write("Unhandled exception on the UI thread", e.Exception);
                viewModel.ReportError(e.Exception.Message);
                e.Handled = true;
            };

            window.Opened += async (_, _) =>
            {
                await viewModel.InitializeAsync();
                // Started with a file (Explorer "Open with", the installer's file association): preview its import.
                if (desktop.Args is [var path, ..] && (File.Exists(path) || Directory.Exists(path)))
                    viewModel.OpenImport(path);
            };
            // Remember the open tabs so the next start picks up where the user left off.
            // The snapshot is taken on the UI thread; the write runs off it so blocking here cannot deadlock.
            // It is also saved while running, so a crash or power cut loses at most the last half minute of edits.
            var savedTabs = "";
            var autosave = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            autosave.Tick += async (_, _) =>
            {
                var snapshot = viewModel.SnapshotOpenTabs();
                if (snapshot != savedTabs && await Task.Run(() => viewModel.SaveOpenTabsAsync(snapshot)))
                    savedTabs = snapshot; // Otherwise the next tick tries again.
            };
            autosave.Start();
            window.Closing += (_, _) =>
            {
                autosave.Stop();
                var snapshot = viewModel.SnapshotOpenTabs();
                Task.Run(() => viewModel.SaveOpenTabsAsync(snapshot)).GetAwaiter().GetResult();
            };
            // Several singletons (webhook receiver, mock server, capture proxy) are only IAsyncDisposable, so the
            // synchronous Dispose() throws. Dispose asynchronously off the UI thread, and never let a failure while
            // shutting down crash the exit.
            desktop.Exit += (_, _) => DisposeServices();
            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void DisposeServices()
    {
        var services = _services;
        _services = null;
        if (services is null)
            return;
        try
        {
            Task.Run(() => services.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            CrashLog.Write("Error while shutting down services", ex);
        }
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddDispatchCore(DispatchPaths.DefaultDatabase);

        services.AddSingleton<ClipboardService>();
        services.AddSingleton<IClipboardService>(sp => sp.GetRequiredService<ClipboardService>());
        services.AddSingleton<DialogService>();
        services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<DialogService>());
        services.AddSingleton<Func<Dispatch.Infrastructure.Capture.CaptureProxy>>(sp => sp.GetRequiredService<Dispatch.Infrastructure.Capture.CaptureProxy>);
        services.AddSingleton<CopiedTokenTracker>();
        services.AddSingleton<RequestTabServices>();
        services.AddSingleton<MainServices>();

        services.AddSingleton<CollectionsViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<EnvironmentsViewModel>();
        services.AddSingleton<MainWindowViewModel>();

        return services.BuildServiceProvider();
    }
}
