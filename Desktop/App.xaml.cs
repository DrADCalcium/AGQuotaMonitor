using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using QuotaMonitor.Core;

namespace QuotaMonitor.Desktop;

public partial class App : Application
{
    internal static readonly string Data = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntigravityQuotaMonitor");
    internal static readonly string StatusPath = Path.Combine(Data, "statusline.json");
    private Mutex? instance;
    private MonitorWindow? window;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception fatal) RecordCrash(fatal);
        };
        DispatcherUnhandledException += (_, args) => RecordCrash(args.Exception);
        if (e.Args.Contains("--status-line"))
        {
            Shutdown(await Bridge());
            return;
        }
        instance = new Mutex(true, @"Local\AntigravityQuotaMonitor", out bool first);
        if (!first) { Shutdown(); return; }
        try
        {
            Directory.CreateDirectory(Data);
            var trayMode = e.Args.Contains("--tray");
            window = new MonitorWindow();
            MainWindow = window;
            if (!trayMode) window.ShowPanel();
            window.Start(trayMode);
        }
        catch (Exception ex)
        {
            RecordCrash(ex);
            MessageBox.Show($"无法启动额度监视器（{ex.GetType().Name}）。", "AGQuotaMonitor");
            Shutdown(1);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        window?.Stop();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        window?.Stop();
        instance?.Dispose();
        base.OnExit(e);
    }

    private static async Task<int> Bridge()
    {
        string? temp = null;
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var payload = await AgySource.ReadLimited(input, 524288, deadline.Token);
            var report = QuotaParser.ParseStatusLine(payload, DateTimeOffset.UtcNow);
            Directory.CreateDirectory(Data);
            temp = Path.Combine(Data, $"status-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(report));
            File.Move(temp, StatusPath, overwrite: true);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or FormatException or JsonException or UnauthorizedAccessException or OperationCanceledException)
        {
            return 1;
        }
        finally
        {
            try { if (temp is not null) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void RecordCrash(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Data);
            File.AppendAllText(Path.Combine(Data, "crash.log"),
                $"[{DateTimeOffset.Now:O}]\n{ex}\n\n");
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
    }
}
