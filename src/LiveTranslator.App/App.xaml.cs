using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;

using LiveTranslator.App.Services;
using LiveTranslator.App.Views;

namespace LiveTranslator.App;

public partial class App : Application
{
    private AppHost? _host;
    private Mutex? _instance; // owned until the process ends

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => WriteCrashLog(args.ExceptionObject as Exception);

        // From here on an exception would be reported but leave a process without any window behind.
        try
        {
            if (!ClaimDataDirectory())
            {
                MessageBox.Show("Live Translator 已经在运行。", "Live Translator", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            StartUp(e);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
            MessageBox.Show($"启动失败：{ex.Message}\n\n详情已写入 {CrashLogPath}\n如果问题出在设置，可以把 {AppHost.DataDirectory} 里的 settings.json 改名后再启动。",
                "Live Translator", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// Two copies sharing a data directory would overwrite each other's settings. Copies with their own
    /// LIVETRANSLATOR_HOME may run side by side.
    /// </summary>
    private bool ClaimDataDirectory()
    {
        var id = SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(AppHost.DataDirectory).ToUpperInvariant()));
        try
        {
            _instance = new Mutex(initiallyOwned: true, @"Local\LiveTranslator-" + Convert.ToHexString(id), out var createdNew);
            // Reopened right after closing: the previous copy may still be on its way out.
            return createdNew || _instance.WaitOne(TimeSpan.FromSeconds(2));
        }
        catch (AbandonedMutexException)
        {
            return true; // it has ended just now, which makes this copy the owner
        }
        catch (UnauthorizedAccessException)
        {
            return false; // held by a copy running as administrator
        }
    }

    private void StartUp(StartupEventArgs e)
    {
        // --no-captions: manual/testing mode on machines without Windows Live Captions.
        var captionsEnabled = !e.Args.Any(a => a.Equals("--no-captions", StringComparison.OrdinalIgnoreCase));
        _host = new AppHost(Dispatcher, captionsEnabled);

        var main = new MainWindow(_host);
        MainWindow = main;
        main.Show();
        _host.Start();

        if (_host.Store.RecoveredBackupPath is { } backup)
            MessageBox.Show(main, $"设置文件已损坏，已备份到：\n{backup}\n并恢复为默认设置。", "Live Translator",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        if (_host.Store.UnreadableKeyProfiles is { Count: > 0 } names)
            MessageBox.Show(main, $"以下服务的 API Key 无法解密（可能是在其他 Windows 账户或电脑上保存的）：\n{string.Join("、", names)}\n\n请在设置中重新填写。填写之前，原来的内容会保留在设置文件里。",
                "Live Translator", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is { } host)
        {
            // Off the UI thread: disposal awaits background work that must not need the dispatcher.
            Task.Run(() => host.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3));
        }
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog(e.Exception);
        MessageBox.Show($"发生未处理的错误：{e.Exception.Message}\n\n详情已写入 {CrashLogPath}", "Live Translator",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private static string CrashLogPath => Path.Combine(AppHost.DataDirectory, "error.log");

    private static void WriteCrashLog(Exception? ex)
    {
        if (ex is null)
            return;
        try
        {
            Directory.CreateDirectory(AppHost.DataDirectory);
            File.AppendAllText(CrashLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
