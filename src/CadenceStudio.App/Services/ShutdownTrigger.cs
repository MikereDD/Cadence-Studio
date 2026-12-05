namespace CadenceStudio.App.Services;

/// <summary>What asked Cadence Studio to exit; logged so unexpected shutdowns can be attributed.</summary>
public enum ShutdownTrigger
{
    TrayMenuExit,
    MainWindowClose,
    UpdateInstall,
    UpdateHealthRejected,
    SecondInstance,
    WindowsSessionEnding
}

public static class ShutdownTriggerText
{
    public static string Describe(ShutdownTrigger trigger) => trigger switch
    {
        ShutdownTrigger.TrayMenuExit => "tray menu Exit",
        ShutdownTrigger.MainWindowClose => "main window close",
        ShutdownTrigger.UpdateInstall => "update install",
        ShutdownTrigger.UpdateHealthRejected => "rejected updater startup-health handoff",
        ShutdownTrigger.SecondInstance => "second instance handed off to the running instance",
        ShutdownTrigger.WindowsSessionEnding => "Windows session ending",
        _ => trigger.ToString()
    };

    public static string RequestLogLine(ShutdownTrigger trigger) =>
        $"Shutdown requested: {Describe(trigger)}.";

    /// <summary>Lines a second launch writes to the profile log before handing off and exiting.</summary>
    public static IReadOnlyList<string> SecondInstanceHandoffLogLines(int processId) =>
    [
        $"Second instance PID={processId} found a running instance for this profile; activating it.",
        RequestLogLine(ShutdownTrigger.SecondInstance)
    ];

    public static string CompletionLogLine(ShutdownTrigger? trigger) =>
        $"Cadence Studio shutdown completed ({(trigger is { } value ? Describe(value) : "trigger not recorded")}).";
}
