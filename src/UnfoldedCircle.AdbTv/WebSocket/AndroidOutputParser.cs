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

    /// <summary><c>-3</c> lists third-party apps only. With the system apps, the list would have hundreds of entries nobody can start.</summary>
    public const string InstalledPackagesCommand = "pm list packages -3";

    public const string HomeScreensCommand =
        "cmd package query-activities --brief -a android.intent.action.MAIN -c android.intent.category.HOME";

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

    public static List<string> ParseInstalledPackages(ReadOnlySpan<char> output)
    {
        // package:com.example.app
        var packageNames = new List<string>();
        foreach (var outputLine in output.EnumerateLines())
        {
            var line = outputLine.Trim();
            if (line.StartsWith(PackagePrefix, StringComparison.Ordinal) && LooksLikePackageName(line[PackagePrefix.Length..]))
                packageNames.Add(line[PackagePrefix.Length..].ToString());
        }

        return packageNames;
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
