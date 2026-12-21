using System.Diagnostics;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI.Startup;

internal sealed class NativeHost(Composition resources, MainWindow window, AppSessionHost sessions,
    IAppUpdateInstaller updates, NativeLifecycleJournal? log) : IAsyncDisposable
{
    public MainWindow Window { get; } = window;
    public AppSessionHost Sessions { get; } = sessions;
    public IAppUpdateInstaller Updates { get; } = updates;

    public void LogFatal(Exception exception)
    {
        Trace.WriteLine($"Native client terminated: {exception.GetType().Name}");
        log?.Write("Critical", exception.GetType().Name);
    }

    public void LogStarted()
    {
        Trace.WriteLine("Native client started");
        log?.Write("Information");
    }

    public void LogPageMotionFailure(Exception exception)
    {
        Trace.WriteLine($"Page transitions disabled; static content retained: " +
            $"{exception.GetType().Name}, 0x{exception.HResult:X8}");
        log?.Write("Warning");
    }

    public async ValueTask DisposeAsync()
    {
        await Window.StopAsync();
        await Sessions.DisposeAsync();
        Trace.WriteLine("Native client drained");
        log?.Write("Information");
        await resources.DisposeAsync();
    }
}
