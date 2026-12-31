using System.Collections.Concurrent;
using System.Diagnostics;

namespace UnfoldedCircle.AdbTv.WebSocket;

/// <summary>
/// Everything the polling loop remembers about the apps of one device. Created when polling starts and dropped as a whole
/// on unsubscribe.
/// </summary>
internal sealed class EntityAppState
{
    /// <summary>Shown instead of an app name while the home screen is in front. Selecting it goes there.</summary>
    public const string HomeScreenName = "Home Screen";

    /// <summary>Shown while the device is off, like in other integrations. Not an option that can be selected.</summary>
    public const string NoAppName = "--";

    /// <summary>
    /// An app needs a moment to come to the front, and waking up takes a few seconds. Six seconds were enough for both on a
    /// Google TV Streamer, and they cover at least one poll at the default interval of five seconds.
    /// </summary>
    private static readonly TimeSpan ActiveAppHoldTime = TimeSpan.FromSeconds(6);

    private readonly Lock _optionsLock = new();
    private List<string>? _optionsApps;
    private string? _optionsExtraApp;
    private bool _activeAppCanStart;
    private long? _selectedTimestamp;

    public int PollsSinceRefresh { get; set; }
    public int PollsSinceLabelAttempt { get; set; }

    /// <summary>
    /// Right after a selection the previous app is still in front, and a device that is waking up still counts as off.
    /// Neither must replace the chosen option.
    /// </summary>
    public bool HoldsActiveApp => _selectedTimestamp is { } selected && Stopwatch.GetElapsedTime(selected) < ActiveAppHoldTime;

    /// <summary>
    /// The last known app in front, <see cref="HomeScreenName"/> or <see cref="NoAppName"/>. This is the current option. It
    /// does not have to be one of the options.
    /// </summary>
    public string? ActiveApp { get; private set; }

    /// <summary>The current options. <see langword="null"/> until the apps are known.</summary>
    public string[]? Options { get; private set; }

    public HashSet<string>? HomePackages { get; set; }

    /// <summary>
    /// All packages with an entry in a launcher. Empty if the device could not tell, <see langword="null"/> until it has been
    /// asked.
    /// </summary>
    public HashSet<string>? StartablePackages { get; private set; }

    /// <summary>Names by package. If the lookup failed, the name is the package name.</summary>
    public ConcurrentDictionary<string, string> SystemAppNames { get; } = new(StringComparer.Ordinal);

    /// <param name="name">Name of the app, <see cref="HomeScreenName"/> or <see cref="NoAppName"/>.</param>
    /// <param name="canStart">Whether the app can be selected. Some system apps, such as an HDMI input, can only be shown.</param>
    public void SetActiveApp(string name, bool canStart)
    {
        lock (_optionsLock)
        {
            ActiveApp = name;
            _activeAppCanStart = canStart;
        }
    }

    /// <summary>Every device has apps that can be started, so an empty answer does not replace a known one.</summary>
    public void SetStartablePackages(HashSet<string> packages)
    {
        if (packages.Count > 0 || StartablePackages is null)
            StartablePackages = packages;
    }

    public bool CanStart(string packageName) => StartablePackages?.Contains(packageName) is true;

    /// <summary>
    /// Finds a system app that has been in front before by its name, ignoring case. Apps that can't be started, such as an
    /// HDMI input or the screen saver, are left out.
    /// </summary>
    public (string PackageName, string Name)? FindSystemApp(string option)
    {
        foreach (var (packageName, name) in SystemAppNames)
        {
            if (name.Equals(option, StringComparison.OrdinalIgnoreCase) && CanStart(packageName))
                return (packageName, name);
        }

        return null;
    }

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
    /// Builds the options if the app list or the system app in front changed since the last call. Returns
    /// <see langword="true"/> if they are different from before and have to be sent.
    /// </summary>
    /// <param name="apps">The current app list. A changed list is always a new instance.</param>
    public bool UpdateOptions(List<string> apps)
    {
        // The poll and the background lookup of the names can get here at the same time.
        lock (_optionsLock)
        {
            var extraApp = _activeAppCanStart && ActiveApp is not (null or HomeScreenName or NoAppName) && !apps.Contains(ActiveApp)
                ? ActiveApp
                : null;
            if (ReferenceEquals(apps, _optionsApps) && string.Equals(extraApp, _optionsExtraApp, StringComparison.Ordinal))
                return false;

            _optionsApps = apps;
            _optionsExtraApp = extraApp;
            string[] options = extraApp is null ? [.. apps, HomeScreenName] : [.. apps, extraApp, HomeScreenName];
            // A new list can have the same names as before.
            if (Options is { } currentOptions && currentOptions.AsSpan().SequenceEqual(options))
                return false;

            Options = options;
            return true;
        }
    }
}
