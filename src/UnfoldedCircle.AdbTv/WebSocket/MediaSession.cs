using System.Globalization;

namespace UnfoldedCircle.AdbTv.WebSocket;

/// <summary>The states of android.media.session.PlaybackState with a position to show. The others are stopped, failed or connecting.</summary>
internal enum PlaybackState
{
    Paused = 2,
    Playing = 3,
    FastForwarding = 4,
    Rewinding = 5,
    Buffering = 6
}

/// <summary>
/// What an app announces to Android about the media it plays. Points into the answer of the device, so nothing is copied
/// while the media stays the same.
/// </summary>
internal readonly ref struct MediaSession
{
    /// <summary>
    /// The state only has the position of the last change and the time of it. The uptime uses the same clock, so the
    /// current position can be calculated without another command.
    /// </summary>
    public const string Command = "cat /proc/uptime; dumpsys media_session | grep -E '^ +(package=|state=PlaybackState|metadata:)'";

    /// <summary>ACTION_SEEK_TO of android.media.session.PlaybackState. Live TV, for example, does not have it.</summary>
    private const long ActionSeekTo = 1 << 8;

    /// <summary>Title and more in one line. Only used to notice new media.</summary>
    public ReadOnlySpan<char> Description { get; private init; }

    /// <summary>Position at the time of the query, in milliseconds.</summary>
    public long PositionMs { get; private init; }

    public PlaybackState State { get; private init; }

    /// <summary>
    /// Finds the first session of the app that can seek. None is normal: most apps only have a session while they play
    /// something.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> output, ReadOnlySpan<char> packageName, out MediaSession session)
    {
        // 499253.43 1806443.63
        //       package=com.spotify.tv.android
        //       state=PlaybackState {state=PAUSED(2), position=279439, buffered position=0, speed=0.0, updated=482029095, actions=241660, ...
        //       metadata: size=24, description=Title, Artist, Album
        // Android 11 prints the number of the state only: {state=2, position=...
        session = default;
        long uptimeMs = 0;
        var isRequestedPackage = false;
        long? positionMs = null;
        PlaybackState state = default;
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
                positionMs = GetSeekablePosition(line, uptimeMs, out state);
            }
            else if (positionMs is { } position && line.StartsWith("metadata:", StringComparison.Ordinal))
            {
                var descriptionIndex = line.IndexOf("description=", StringComparison.Ordinal);
                session = new MediaSession
                {
                    Description = descriptionIndex < 0 ? default : line[descriptionIndex..],
                    PositionMs = position,
                    State = state
                };
                return true;
            }
        }

        return false;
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

    /// <summary>
    /// Whether the device lets the helper read and control the media sessions. Android 9 doesn't. <see langword="null"/> if the
    /// helper could not tell.
    /// </summary>
    public static bool? ParseAccess(ReadOnlySpan<char> output) => output.Trim() switch
    {
        "allowed" => true,
        "denied" => false,
        _ => null
    };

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
    private static long? GetSeekablePosition(ReadOnlySpan<char> line, long uptimeMs, out PlaybackState state)
    {
        state = GetState(line);
        if (state is not (PlaybackState.Paused or PlaybackState.Playing or PlaybackState.FastForwarding or PlaybackState.Rewinding or PlaybackState.Buffering)
            || GetNumber(line, "actions=") is not { } actions || ((long)actions & ActionSeekTo) == 0
            || GetNumber(line, " position=") is not { } position)
            return null;

        // Only while playing, the position moves on with the clock.
        if (state is not PlaybackState.Playing || GetNumber(line, "speed=") is not { } speed || GetNumber(line, "updated=") is not { } updated)
            return (long)position;

        // YouTube says it is playing while it loads the media after a seek, but with a speed of zero.
        if (speed == 0)
            state = PlaybackState.Buffering;

        return (long)(position + Math.Max(0, uptimeMs - updated) * speed);
    }

    /// <summary><c>{state=3,</c> on Android 11 (Fire TV), <c>{state=PLAYING(3),</c> on Android 14. Zero, which stands for no state, if it is neither.</summary>
    private static PlaybackState GetState(ReadOnlySpan<char> line)
    {
        var value = GetValue(line, "{state=");
        var bracketIndex = value.IndexOf('(');
        if (bracketIndex >= 0)
            value = value[(bracketIndex + 1)..].TrimEnd(')');

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? (PlaybackState)number : default;
    }

    private static double? GetNumber(ReadOnlySpan<char> line, ReadOnlySpan<char> name)
        => double.TryParse(GetValue(line, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>The text between the name and the next comma. Empty if there is none.</summary>
    private static ReadOnlySpan<char> GetValue(ReadOnlySpan<char> line, ReadOnlySpan<char> name)
    {
        var index = line.IndexOf(name, StringComparison.Ordinal);
        if (index < 0)
            return default;

        var value = line[(index + name.Length)..];
        var endIndex = value.IndexOf(',');
        return endIndex > 0 ? value[..endIndex] : default;
    }
}
