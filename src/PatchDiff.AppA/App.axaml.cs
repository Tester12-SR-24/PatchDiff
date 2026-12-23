using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace PatchDiff;

public class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // Background failures are written to the local crash log. Never create a
        // dialog for an unobserved task: recurring watcher faults otherwise enqueue
        // an unbounded number of windows and can exhaust memory during large updates.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Report("ui-thread", e.Exception);
            e.Handled = true; // keep the window alive; the failure is logged and surfaced
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Report("app-domain", e.ExceptionObject as Exception ?? new Exception("Unknown fatal error"));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Report("unobserved-task", e.Exception);
            e.SetObserved();
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var main = new MainWindow();
            if (main.StartHiddenToTray)
            {
                // Tray start: keep the window hidden — the tray icon opens it. Explicit
                // shutdown so zero visible windows doesn't tear the app down.
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            }
            else
            {
                desktop.MainWindow = main;
            }

            // A second launch hands over through the instance pipe instead of starting a
            // rival process: the open window comes forward and says why nothing new opened.
            SingleInstance.StartServer(() => Dispatcher.UIThread.Post(main.ReportAlreadyRunning));
        }
        base.OnFrameworkInitializationCompleted();
    }

    static void Report(string phase, Exception exception)
    {
        try
        {
            var dir = Path.Combine(PatchDiff.Services.SnapshotStore.DataRoot, "logs");
            Directory.CreateDirectory(dir);
            // ToString() walks inner exceptions — TargetInvocationException and
            // aggregate wrappers are useless without the inner root cause.
            File.AppendAllText(
                Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss} [{phase}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { /* logging must never throw */ }

    }
}
