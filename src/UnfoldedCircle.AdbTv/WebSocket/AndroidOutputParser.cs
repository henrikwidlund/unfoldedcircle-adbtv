namespace UnfoldedCircle.AdbTv.WebSocket;

/// <summary>
/// Reads the answers to the shell commands behind the app list and the app in front. The formats are not documented by
/// Android and differ between versions, so the examples come from real devices.
/// </summary>
internal static class AndroidOutputParser
{
    /// <summary>
    /// Google TV Streamer (Android 14) prints <c>topResumedActivity=</c>, Fire TV (Android 11) only
    /// <c>mResumedActivity:</c>. If there are several matches, the first one is in front.
    /// </summary>
    public const string ForegroundActivityCommand = "dumpsys activity activities | grep -E 'topResumedActivity=|mResumedActivity:'";

    private const string QueryActivitiesCommand = "cmd package query-activities --brief -a android.intent.action.MAIN -c android.intent.category.";

    /// <summary>
    /// Third-party packages first, then everything that has an entry in a launcher. TV apps often only have the one for TV
    /// launchers. In one command, so it stays one round trip.
    /// </summary>
    public const string PackagesCommand =
        $"pm list packages -3; {QueryActivitiesCommand}LAUNCHER; {QueryActivitiesCommand}LEANBACK_LAUNCHER";

    public const string HomeScreensCommand = $"{QueryActivitiesCommand}HOME";

    private const string PackagePrefix = "package:";

    /// <summary>
    /// Package of the app in front. No match is normal, for example while the screen saver runs or an app is just starting.
    /// </summary>
    public static string? ParseForegroundPackage(ReadOnlySpan<char> output)
    {
        // Google TV: topResumedActivity=ActivityRecord{f91518c u0 com.example.app/.MainActivity t2958}
        // Fire TV:   mResumedActivity: ActivityRecord{f91518c u0 com.example.app/.MainActivity t2958}
        foreach (var line in output.EnumerateLines())
        {
            if (TryGetComponentPackage(line, out var packageName))
                return packageName.ToString();
        }

        return null;
    }

    /// <summary>All home screens, not only the default one: a launcher can also take over without being the default.</summary>
    public static HashSet<string> ParseHomePackages(ReadOnlySpan<char> output)
    {
        // Two lines for each activity:
        //   priority=2 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
        //   com.google.android.apps.tv.launcherx/.home.HomeActivity
        var packageNames = new HashSet<string>(StringComparer.Ordinal);
        var packageNamesLookup = packageNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var isPlaceholder = false;
        foreach (var outputLine in output.EnumerateLines())
        {
            var line = outputLine.Trim();
            if (line.StartsWith("priority=", StringComparison.Ordinal))
            {
                // The settings app registers "FallbackHome" with priority -1000. Android shows it only until the real home
                // screen can start. Counted as a home screen, the settings would be reported as "Home Screen".
                isPlaceholder = line.StartsWith("priority=-", StringComparison.Ordinal);
            }
            else if (!isPlaceholder && TryGetComponentPackage(line, out var packageName))
            {
                packageNamesLookup.Add(packageName);
            }
        }

        return packageNames;
    }

    /// <summary>
    /// Third-party apps without the ones that can't be started, for example overlays, and all packages that can be started.
    /// </summary>
    public static (List<string> Apps, HashSet<string> Startable) ParsePackages(ReadOnlySpan<char> output)
    {
        // package:com.example.app
        // Then two lines for each activity, see ParseHomePackages:
        //   com.example.app/.MainActivity
        var apps = new List<string>();
        var startable = new HashSet<string>(StringComparer.Ordinal);
        var startableLookup = startable.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var outputLine in output.EnumerateLines())
        {
            var line = outputLine.Trim();
            if (line.StartsWith(PackagePrefix, StringComparison.Ordinal))
            {
                if (LooksLikePackageName(line[PackagePrefix.Length..]))
                    apps.Add(line[PackagePrefix.Length..].ToString());
            }
            else if (TryGetComponentPackage(line, out var packageName))
            {
                startableLookup.Add(packageName);
            }
        }

        // Every device has apps that can be started. Without any, the query failed, and a list with too many apps is better
        // than an empty one.
        if (startable.Count > 0)
            apps.RemoveAll(packageName => !startable.Contains(packageName));

        return (apps, startable);
    }

    /// <summary>Names by package, as printed by the helper. An app without a name gets its package name.</summary>
    public static Dictionary<string, string> ParseAppLabels(ReadOnlySpan<char> output)
    {
        // com.example.app<tab>Example
        var labelsByPackage = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.EnumerateLines())
        {
            var separatorIndex = line.IndexOf('\t');
            if (separatorIndex <= 0)
                continue;

            var packageName = line[..separatorIndex].Trim();
            if (!LooksLikePackageName(packageName))
                continue;

            var label = line[(separatorIndex + 1)..].Trim();
            var name = packageName.ToString();
            labelsByPackage[name] = label.IsEmpty ? name : label.ToString();
        }

        return labelsByPackage;
    }

    public static bool LooksLikePackageName(ReadOnlySpan<char> value)
    {
        return value.Contains('.') && OnlyValidChars(value);

        static bool OnlyValidChars(ReadOnlySpan<char> value)
        {
            foreach (var c in value)
            {
                if (!char.IsLetterOrDigit(c) && c is not '.' and not '_')
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Package of a component such as <c>com.example.app/.MainActivity</c>. Neither a package nor a class name can contain
    /// a slash, so the first one in the line is the separator, and the package starts after the last space before it.
    /// </summary>
    private static bool TryGetComponentPackage(ReadOnlySpan<char> line, out ReadOnlySpan<char> packageName)
    {
        packageName = default;
        var separatorIndex = line.IndexOf('/');
        if (separatorIndex <= 0)
            return false;

        var beforeSeparator = line[..separatorIndex];
        packageName = beforeSeparator[(beforeSeparator.LastIndexOf(' ') + 1)..];
        return LooksLikePackageName(packageName);
    }
}
