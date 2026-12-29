using System.Globalization;

namespace UnfoldedCircle.AdbTv.WebSocket;

/// <summary>What an app announces to Android about the media it plays.</summary>
/// <param name="PackageName">Package of the app.</param>
/// <param name="Description">Title and more in one line. Only used to notice new media.</param>
/// <param name="PositionMs">Position at the time of the query, in milliseconds.</param>
internal sealed record MediaSession(string PackageName, string Description, long PositionMs)
{
    /// <summary>
    /// The state only has the position of the last change and the time of it. The uptime uses the same clock, so the
    /// current position can be calculated without another command.
    /// </summary>
    public const string Command = "cat /proc/uptime; dumpsys media_session | grep -E '^ +(package=|state=PlaybackState|metadata:)'";

    /// <summary>The states of android.media.session.PlaybackState with a position to show. The others are stopped, failed or connecting.</summary>
    private enum PlaybackState
    {
        Paused = 2,
        Playing = 3,
        FastForwarding = 4,
        Rewinding = 5,
        Buffering = 6
    }

    /// <summary>ACTION_SEEK_TO of android.media.session.PlaybackState. Live TV, for example, does not have it.</summary>
    private const long ActionSeekTo = 1 << 8;

    /// <summary>
    /// First session of the app that can seek, or <see langword="null"/>. That is normal: most apps only have a session
    /// while they play something.
    /// </summary>
    public static MediaSession? Parse(ReadOnlySpan<char> output, string packageName)
    {
        // 499253.43 1806443.63
        //       package=com.spotify.tv.android
        //       state=PlaybackState {state=PAUSED(2), position=279439, buffered position=0, speed=0.0, updated=482029095, actions=241660, ...
        //       metadata: size=24, description=Title, Artist, Album
        long uptimeMs = 0;
        var isRequestedPackage = false;
        long? positionMs = null;
        foreach (var outputLine in output.EnumerateLines())
        {
            var line = outputLine.Trim();
            if (uptimeMs == 0 && TryParseUptime(line, out uptimeMs))
                continue;

            if (line.StartsWith("package=", StringComparison.Ordinal))
            {
                isRequestedPackage = line["package=".Length..].SequenceEqual(packageName);
                positionMs = null;
            }
            else if (isRequestedPackage && line.StartsWith("state=PlaybackState", StringComparison.Ordinal))
            {
                positionMs = GetSeekablePosition(line, uptimeMs);
            }
            else if (positionMs is { } position && line.StartsWith("metadata:", StringComparison.Ordinal))
            {
                var descriptionIndex = line.IndexOf("description=", StringComparison.Ordinal);
                return new MediaSession(packageName, descriptionIndex < 0 ? string.Empty : line[descriptionIndex..].ToString(), position);
            }
        }

        return null;
    }

    /// <summary>Duration in seconds and title, as printed by the helper. An empty answer is normal: the app announces no duration.</summary>
    public static (int Duration, string Title) ParseDuration(ReadOnlySpan<char> output)
    {
        // 3000000<tab>Title
        foreach (var line in output.EnumerateLines())
        {
            var separatorIndex = line.IndexOf('\t');
            if (separatorIndex > 0 && long.TryParse(line[..separatorIndex], NumberStyles.None, CultureInfo.InvariantCulture, out var durationMs))
                return ((int)Math.Min(durationMs / 1000, int.MaxValue), line[(separatorIndex + 1)..].Trim().ToString());
        }

        return (0, string.Empty);
    }

    private static bool TryParseUptime(ReadOnlySpan<char> line, out long uptimeMs)
    {
        // Seconds since the start, then the idle time of all cores.
        uptimeMs = 0;
        var separatorIndex = line.IndexOf(' ');
        if (separatorIndex <= 0 || !double.TryParse(line[..separatorIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            return false;

        uptimeMs = (long)(seconds * 1000);
        return true;
    }

    /// <summary>Current position in milliseconds, or <see langword="null"/> if there is nothing to seek in.</summary>
    private static long? GetSeekablePosition(ReadOnlySpan<char> line, long uptimeMs)
    {
        if (GetNumber(line, "{state=", '(', ')') is not { } stateNumber
            || GetNumber(line, "actions=") is not { } actions || ((long)actions & ActionSeekTo) == 0
            || GetNumber(line, " position=") is not { } position)
            return null;

        var state = (PlaybackState)(int)stateNumber;
        if (state is not (PlaybackState.Paused or PlaybackState.Playing or PlaybackState.FastForwarding or PlaybackState.Rewinding or PlaybackState.Buffering))
            return null;

        // Only while playing, the position moves on with the clock.
        if (state is not PlaybackState.Playing || GetNumber(line, "speed=") is not { } speed || GetNumber(line, "updated=") is not { } updated)
            return (long)position;

        return (long)(position + Math.Max(0, uptimeMs - updated) * speed);
    }

    private static double? GetNumber(ReadOnlySpan<char> line, ReadOnlySpan<char> name, char start = '=', char end = ',')
    {
        var index = line.IndexOf(name, StringComparison.Ordinal);
        if (index < 0)
            return null;

        var value = start == '=' ? line[(index + name.Length)..] : line[index..][(line[index..].IndexOf(start) + 1)..];
        var endIndex = value.IndexOf(end);
        return endIndex > 0 && double.TryParse(value[..endIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}
