using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Dvd360.App;

public partial class App : Application
{
    private static string LogPath => AppSettings.IsPortable
        ? Path.Combine(Dvd360.Core.Video.VideoConverter.ProgramFolder, "error.log")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DVD360", "error.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;
        // errors outside the UI thread (background tasks, finalizers) must leave a trace too
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log("Unhandled (domain)", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log("Unobserved task", a.Exception); a.SetObserved(); };
        if (AppSettings.IsPortable)
            Dvd360.Core.Video.VideoConverter.ToolsFolderOverride = Path.Combine(Dvd360.Core.Video.VideoConverter.ProgramFolder, "ffmpeg");
        base.OnStartup(e);
    }

    internal static void Log(string what, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:u} {what}\n{ex}\n\n");
        }
        catch { }
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("Unhandled (UI)", e.Exception);
        MessageBox.Show(e.Exception.Message, "DVD 360", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
