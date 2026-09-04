using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using System;
using System.Collections.Generic;
using System.IO;


namespace Firefly;

public partial class App : Application
{

    public static new App Current => (App)Application.Current;


    private System.Timers.Timer _gcTimer;


    private MainWindow? _window;


    private TrayWindow _trayWindow;


    public App()
    {
        InitializeComponent();
        UnhandledException += App_UnhandledException;
        _gcTimer = new(TimeSpan.FromSeconds(60));
        _gcTimer.Elapsed += (_, _) => GC.Collect();
        _gcTimer.Start();
    }



    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var instance = AppInstance.FindOrRegisterForKey("FireflyCompanion");
        if (!instance.IsCurrent)
        {
            await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            Environment.Exit(0);
        }
        else
        {
            instance.Activated += AppInstanceInstance_Activated;
        }
        try
        {
            _window = new();
            if (IsMinecraftBackgroundStartupRequested())
                _window.RequestStartHidden();
            _trayWindow = new();
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog("startup-error.log", ex.ToString());
            throw;
        }

        // Phase 5: the AI-enabled MainWindow is now the primary pet surface.
        // Legacy auxiliary Live2D windows are restored only for developer mode;
        // otherwise they would duplicate the character without owning the
        // companion audio/expression pipeline.
        if (UserSettingsStore.Load().DebugMode)
            RestoreLive2dWindows();
        _window.Activate();
    }


    private static bool IsMinecraftBackgroundStartupRequested()
    {
        string? value = Environment.GetEnvironmentVariable("FIREFLY_START_HIDDEN");
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
    }


    public void ShowMainWindow()
    {
        _window ??= new();
        _window.Show();
    }


    public void ExitApplication()
    {
        _window?.PrepareForExit();
        Environment.Exit(0);
    }


    private bool RestoreLive2dWindows()
    {
        if (_window is null)
            return false;

        var savedStates = Live2dWindowState.LoadAll();
        if (savedStates.Count == 0)
            return false;

        var toDelete = new List<string>();
        int restoredCount = 0;

        foreach (var state in savedStates)
        {
            if (!Live2dWindowState.IsMonitorAvailable(state.MonitorDevice))
            {
                toDelete.Add(state.Id);
                continue;
            }

            try
            {
                _window.RestoreLive2dWindow(state);
                restoredCount++;
            }
            catch
            {
                toDelete.Add(state.Id);
            }
        }

        foreach (var id in toDelete)
        {
            Live2dWindowState.DeleteById(id);
        }

        return restoredCount > 0;
    }


    private void AppInstanceInstance_Activated(object? sender, AppActivationArguments e)
    {
        _window?.DispatcherQueue.TryEnqueue(ShowMainWindow);
    }


    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteDiagnosticLog(
            "ui-unhandled-error.log",
            $"{e.Message}{Environment.NewLine}{e.Exception}");
    }


    private static void WriteDiagnosticLog(string fileName, string content)
    {
        try
        {
            string logsPath = Path.Combine(Environment.CurrentDirectory, "logs");
            Directory.CreateDirectory(logsPath);
            File.WriteAllText(Path.Combine(logsPath, fileName), content);
        }
        catch
        {
        }
    }


}
