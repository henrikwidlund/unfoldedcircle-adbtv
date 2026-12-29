using System.Collections.Concurrent;
using System.Diagnostics;

namespace UnfoldedCircle.AdbTv.WebSocket;

/// <summary>
/// Everything the polling loop remembers about the apps of one device. Created when polling starts and dropped as a whole
/// on unsubscribe.
/// </summary>
internal sealed class EntityAppState
{
    // Shown instead of an app name while the home screen is in front or the device sleeps. Selecting them goes there.
    public const string HomeScreenName = "Home Screen";
    public const string DeviceOffName = "Off";

    /// <summary>
    /// An app needs a moment to come to the front, and waking up takes a few seconds. Six seconds were enough for both on a
    /// Google TV Streamer, and they cover at least one poll at the default interval of five seconds.
    /// </summary>
    private static readonly TimeSpan ActiveAppHoldTime = TimeSpan.FromSeconds(6);

    private readonly Lock _optionsLock = new();
    private List<string>? _optionsApps;
    private string? _optionsActiveApp;
    private long? _selectedTimestamp;

    public int PollsSinceRefresh { get; set; }
    public int PollsSinceLabelAttempt { get; set; }

    /// <summary>
    /// Right after a selection the previous app is still in front, and a device that is waking up still counts as off.
    /// Neither must replace the chosen option.
    /// </summary>
    public bool HoldsActiveApp => _selectedTimestamp is { } selected && Stopwatch.GetElapsedTime(selected) < ActiveAppHoldTime;

    /// <summary>The last known app in front, <see cref="HomeScreenName"/> or <see cref="DeviceOffName"/>.</summary>
    public string? ActiveApp { get; set; }

    /// <summary>The current options. <see langword="null"/> until the apps are known.</summary>
    public string[]? Options { get; private set; }

    /// <summary>The option to send. The Remote can't match it with anything before it got the options.</summary>
    public string? CurrentOption => Options is null ? null : ActiveApp;

    public HashSet<string>? HomePackages { get; set; }

    /// <summary>Names by package. If the lookup failed, the name is the package name.</summary>
    public ConcurrentDictionary<string, string> SystemAppNames { get; } = new(StringComparer.Ordinal);

    public void HoldActiveApp() => _selectedTimestamp = Stopwatch.GetTimestamp();

    public void ReleaseActiveApp() => _selectedTimestamp = null;

    /// <summary>The next poll asks the device again for the home screens and for names that could not be read.</summary>
    public void ForgetUncertain()
    {
        HomePackages = null;
        foreach (var (packageName, name) in SystemAppNames)
        {
            if (name.Equals(packageName, StringComparison.Ordinal))
                SystemAppNames.TryRemove(packageName, out _);
        }
    }

    /// <summary>
    /// Builds the options if the app list or the app in front changed since the last call. Returns <see langword="true"/>
    /// if they are different from before and have to be sent.
    /// </summary>
    /// <param name="apps">The current app list. A changed list is always a new instance.</param>
    public bool UpdateOptions(List<string> apps)
    {
        // The poll and the background lookup of the names can get here at the same time.
        lock (_optionsLock)
        {
            var activeApp = ActiveApp;
            if (ReferenceEquals(apps, _optionsApps) && string.Equals(activeApp, _optionsActiveApp, StringComparison.Ordinal))
                return false;

            _optionsApps = apps;
            _optionsActiveApp = activeApp;
            var options = GetSelectOptions(apps, activeApp);
            // Usually only the app in front changed, from one listed app to another.
            if (Options is { } currentOptions && currentOptions.AsSpan().SequenceEqual(options))
                return false;

            Options = options;
            return true;
        }
    }

    /// <summary>
    /// The installed apps, <see cref="HomeScreenName"/> and <see cref="DeviceOffName"/>. The current option has to be one
    /// of the options, so a system app is added while it is in front.
    /// </summary>
    public static string[] GetSelectOptions(List<string> apps, string? activeApp)
        => activeApp is null or HomeScreenName or DeviceOffName || apps.Contains(activeApp)
            ? [.. apps, HomeScreenName, DeviceOffName]
            : [.. apps, activeApp, HomeScreenName, DeviceOffName];
}
