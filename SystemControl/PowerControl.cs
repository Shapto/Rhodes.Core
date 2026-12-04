using System.Diagnostics;

namespace Rhodes.Core.SystemControl;

/// <summary>
/// A power button press from the home page: "sleep", "poweroff" or "reboot".
/// </summary>
public sealed record PowerRequest(string Action);

/// <summary>
/// Sleeps, shuts down or restarts the laptop through systemctl, so it can be done from another device.
/// The command runs a moment after the request returns, so the page still gets its answer.
/// systemctl asks polkit first: started from a terminal in the KDE session it's allowed as is; run as a service it needs
/// the polkit rule from Rhodes.Core's README.
/// </summary>
public sealed class PowerControl
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(1.5);
    private static readonly IReadOnlyDictionary<string, string> SystemctlVerbs = new Dictionary<string, string>
    {
        ["sleep"] = "suspend",
        ["poweroff"] = "poweroff",
        ["reboot"] = "reboot",
    };

    private readonly ILogger<PowerControl> logger;

    public PowerControl(ILogger<PowerControl> logger)
    {
        this.logger = logger;
    }

    /// <summary>
    /// What went wrong with the last press, shown on the SYSTEM panel until the next press.
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Starts the action in the background. Returns an error text when it can't even be tried, or null.
    /// </summary>
    public string? Request(string? action)
    {
        if (!OperatingSystem.IsLinux())
        {
            return "Power control only works when the core runs on Linux.";
        }

        if (action is null || !SystemctlVerbs.TryGetValue(action, out var systemctlVerb))
        {
            return "Unknown power action. Use sleep, poweroff or reboot.";
        }

        LastError = null;
        logger.LogWarning("Power action \"{Action}\" requested from the home page.", action);
        _ = Task.Run(() => RunSystemctlAsync(systemctlVerb));
        return null;
    }

    private async Task RunSystemctlAsync(string systemctlVerb)
    {
        await Task.Delay(StartDelay);
        // --no-ask-password: fail right away instead of waiting for a password prompt nobody can answer.
        var startInfo = new ProcessStartInfo("systemctl", $"{systemctlVerb} --no-ask-password")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        try
        {
            using var systemctlProcess = Process.Start(startInfo)!;
            var errorText = await systemctlProcess.StandardError.ReadToEndAsync();
            await systemctlProcess.WaitForExitAsync();
            if (systemctlProcess.ExitCode != 0)
            {
                LastError = $"systemctl {systemctlVerb} failed: {errorText.Trim()}";
                logger.LogError("{PowerError}", LastError);
            }
        }
        catch (Exception exception)
        {
            LastError = $"Couldn't run systemctl {systemctlVerb}: {exception.Message}";
            logger.LogError(exception, "Power action failed.");
        }
    }
}
