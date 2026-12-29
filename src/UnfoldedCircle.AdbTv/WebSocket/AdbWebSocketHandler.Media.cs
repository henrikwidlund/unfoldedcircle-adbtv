using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

using Theodicean.SharpAdb.Services;

using UnfoldedCircle.AdbTv.AdbTv;
using UnfoldedCircle.AdbTv.Logging;
using UnfoldedCircle.Models.Events;
using UnfoldedCircle.Models.Shared;
using UnfoldedCircle.Models.Sync;
using UnfoldedCircle.Server.Extensions;
using UnfoldedCircle.Server.Response;

namespace UnfoldedCircle.AdbTv.WebSocket;

/// <summary>
/// Position and duration of the app in front, and seeking with the touch slider. Taken from the media session every
/// app announces to Android, so it works for all apps that announce a duration.
/// </summary>
internal sealed partial class AdbWebSocketHandler
{
    /// <summary>After lifting the finger. Touching the slider again in the meantime continues choosing.</summary>
    private static readonly TimeSpan SeekDelay = TimeSpan.FromSeconds(1.5);

    /// <summary>The app needs a moment to load. Until then it can still announce the old position.</summary>
    private static readonly TimeSpan SeekHoldTime = TimeSpan.FromSeconds(4);

    /// <summary>
    /// The duration can change without a new title, for example after an advertisement. Counted in polls, so the load
    /// on the device follows the polling interval.
    /// </summary>
    private const int DurationCheckPolls = 12;

    /// <summary>The Remote also sends the current position if a finger rests on the slider. That's not a choice.</summary>
    private const int UnmovedToleranceSeconds = 3;

    private const string MediaSessionCommand =
        "cat /proc/uptime; dumpsys media_session | grep -E '^ +(package=|state=PlaybackState|metadata:)'";

    private const long ActionSeekTo = 1 << 8;
    private readonly ConcurrentDictionary<string, MediaTracker> _mediaTrackers = new(StringComparer.OrdinalIgnoreCase);

    private sealed record MediaSession(string PackageName, string Description, long PositionMs);

    /// <summary>What the Remote was told last. Nothing playing is reported as zero.</summary>
    private readonly record struct ReportedMedia(string Title, int Duration, int Position);

    private sealed class MediaTracker
    {
        public Lock Lock { get; } = new();
        public string? Key { get; set; }
        public string PackageName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public int Duration { get; set; }
        public int PollsUntilDurationCheck { get; set; }

        /// <summary>
        /// Polls to wait if the duration is missing or too short. An app that is still loading announces it soon, others
        /// never do. So the wait doubles every time. Zero while the duration is fine.
        /// </summary>
        public int DurationRetryPolls { get; set; }
        public ReportedMedia? Reported { get; set; }
        public int PreviousPosition { get; set; }

        public CancellationTokenSource? PendingSeek { get; set; }
        public int SeekTarget { get; set; }
        public bool SeekMoved { get; set; }
        public long? LastSeek { get; set; }

        /// <summary>While choosing and right after seeking, the position on the device is not the one to show.</summary>
        public bool HoldsPosition => PendingSeek is not null
            || (LastSeek is { } lastSeek && Stopwatch.GetElapsedTime(lastSeek) < SeekHoldTime);

        public void CancelPendingSeek()
        {
            PendingSeek?.Cancel();
            PendingSeek = null;
        }

        public void DurationChecked(bool isUsable)
        {
            DurationRetryPolls = isUsable ? 0 : Math.Clamp(DurationRetryPolls * 2, 1, DurationCheckPolls);
            PollsUntilDurationCheck = isUsable ? DurationCheckPolls : DurationRetryPolls;
        }
    }

    private bool IsChoosingPosition(string entityId)
    {
        if (!_mediaTrackers.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(entityId.AsSpan().GetBaseIdentifier(), out var tracker))
            return false;

        lock (tracker.Lock)
            return tracker.PendingSeek is not null;
    }

    private void ForgetMedia(ReadOnlySpan<char> baseEntityId)
    {
        if (!_mediaTrackers.GetAlternateLookup<ReadOnlySpan<char>>().TryRemove(baseEntityId, out var tracker))
            return;

        lock (tracker.Lock)
            tracker.CancelPendingSeek();
    }

    private void ForgetAllMedia()
    {
        foreach (var baseEntityId in _mediaTrackers.Keys)
            ForgetMedia(baseEntityId);
    }

    /// <summary>
    /// Updates the media information of the app in front. Only called from the polling loop: one cheap command, and the
    /// helper only for new media and to check the duration from time to time.
    /// </summary>
    private async ValueTask UpdateMediaAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string baseEntityId,
        string entityId,
        AdbTvClientHolder? holder,
        string? foregroundPackage,
        bool forceEmit,
        CancellationToken cancellationToken)
    {
        if (!AppNamesHelper.IsAvailable)
            return;

        var tracker = _mediaTrackers.GetOrAdd(baseEntityId, static _ => new MediaTracker());
        var session = holder is null || foregroundPackage is null
            ? null
            : await GetMediaSessionAsync(holder, foregroundPackage, cancellationToken);
        var key = session is null ? null : $"{session.PackageName}\n{session.Description}";
        bool checkDuration;
        lock (tracker.Lock)
        {
            if (!string.Equals(key, tracker.Key, StringComparison.Ordinal))
            {
                tracker.CancelPendingSeek();
                tracker.LastSeek = null;
                tracker.Key = key;
                tracker.PackageName = session?.PackageName ?? string.Empty;
                tracker.Title = string.Empty;
                tracker.Duration = 0;
                tracker.PollsUntilDurationCheck = 0;
                tracker.DurationRetryPolls = 0;
            }
            else
            {
                tracker.PollsUntilDurationCheck--;
            }

            checkDuration = session is not null
                && (tracker.PollsUntilDurationCheck <= 0
                    || (tracker.DurationRetryPolls == 0 && session.PositionMs / 1000 > tracker.Duration));
        }

        if (checkDuration)
        {
            var (duration, title) = await GetMediaDurationAsync(holder!, session!.PackageName, cancellationToken);
            lock (tracker.Lock)
            {
                tracker.Duration = duration;
                tracker.Title = title;
                tracker.DurationChecked(duration > 0 && session.PositionMs / 1000 <= duration);
            }
        }

        ReportedMedia media;
        ReportedMedia? previous;
        lock (tracker.Lock)
        {
            previous = tracker.Reported;
            media = session is null || tracker.Duration == 0
                ? new ReportedMedia(string.Empty, 0, 0)
                : new ReportedMedia(tracker.Title, tracker.Duration, tracker.HoldsPosition && previous is not null
                    ? previous.Value.Position
                    : (int)Math.Clamp(session.PositionMs / 1000, 0, tracker.Duration));
            if (previous == media && !forceEmit)
                return;

            tracker.PreviousPosition = previous?.Position ?? media.Position;
            tracker.Reported = media;
        }

        await SendMediaAsync(socket, wsId, entityId, media, forceEmit ? null : previous, cancellationToken);
    }

    private Task SendMediaAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string entityId,
        in ReportedMedia media,
        in ReportedMedia? previous,
        CancellationToken cancellationToken)
        => SendMessageAsync(socket,
            ResponsePayloadHelpers.CreateMediaPlayerStateChangedResponsePayload(
                new DeltaMediaPlayerStateChangedEventMessageDataAttributes
                {
                    MediaTitle = string.Equals(media.Title, previous?.Title, StringComparison.Ordinal) ? null : media.Title,
                    MediaDuration = media.Duration == previous?.Duration ? null : (uint)media.Duration,
                    MediaPosition = media.Position == previous?.Position ? null : (uint)media.Position
                },
                entityId),
            wsId, cancellationToken);

    private static async Task<MediaSession?> GetMediaSessionAsync(AdbTvClientHolder holder, string packageName, CancellationToken cancellationToken)
    {
        long uptimeMs = 0;
        string? sessionPackage = null;
        long? positionMs = null;
        MediaSession? result = null;
        await foreach (string answerLine in holder.Connection.ExecuteLinesAsync(MediaSessionCommand, cancellationToken))
        {
            var line = answerLine.AsSpan().Trim();
            if (uptimeMs == 0 && TryParseUptime(line, out uptimeMs))
                continue;

            if (line.StartsWith("package=", StringComparison.Ordinal))
            {
                sessionPackage = line["package=".Length..].ToString();
                positionMs = null;
            }
            else if (line.StartsWith("state=PlaybackState", StringComparison.Ordinal))
            {
                positionMs = GetSeekablePosition(line, uptimeMs);
            }
            else if (line.StartsWith("metadata:", StringComparison.Ordinal)
                     && result is null
                     && positionMs is { } position
                     && packageName.Equals(sessionPackage, StringComparison.Ordinal))
            {
                var separatorIndex = line.IndexOf("description=", StringComparison.Ordinal);
                result = new MediaSession(packageName, separatorIndex < 0 ? string.Empty : line[separatorIndex..].ToString(), position);
            }
        }

        return result;
    }

    private static bool TryParseUptime(ReadOnlySpan<char> line, out long uptimeMs)
    {
        // 147667.32 534808.64: the same clock as "updated" of the playback state
        uptimeMs = 0;
        var separatorIndex = line.IndexOf(' ');
        if (separatorIndex <= 0 || !double.TryParse(line[..separatorIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            return false;

        uptimeMs = (long)(seconds * 1000);
        return true;
    }

    /// <summary>Current position in milliseconds, or <see langword="null"/> if nothing is playing or paused, or seeking is not possible.</summary>
    private static long? GetSeekablePosition(ReadOnlySpan<char> line, long uptimeMs)
    {
        // state=PlaybackState {state=PLAYING(3), position=161856, buffered position=0, speed=1.0, updated=147470349, actions=1049455, ...
        var state = GetNumber(line, "{state=", '(', ')');
        if (state is not (2 or 3 or 4 or 5 or 6)
            || GetNumber(line, "actions=") is not { } actions || ((long)actions & ActionSeekTo) == 0
            || GetNumber(line, " position=") is not { } position)
            return null;

        if (state != 3 || GetNumber(line, "speed=") is not { } speed || GetNumber(line, "updated=") is not { } updated)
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

    private static async Task<(int Duration, string Title)> GetMediaDurationAsync(AdbTvClientHolder holder, string packageName, CancellationToken cancellationToken)
    {
        foreach (var line in await ExecuteHelperAsync(holder, $"uc.adbtv.MediaSession duration {packageName}", cancellationToken) ?? [])
        {
            var separatorIndex = line.IndexOf('\t', StringComparison.Ordinal);
            if (separatorIndex > 0 && long.TryParse(line.AsSpan(0, separatorIndex), NumberStyles.None, CultureInfo.InvariantCulture, out var durationMs))
                return ((int)Math.Min(durationMs / 1000, int.MaxValue), line[(separatorIndex + 1)..].Trim());
        }

        return (0, string.Empty);
    }

    /// <summary>
    /// Seeks once to the last chosen position. While a finger is on the touch slider, the Remote sends the position every
    /// 0.2 seconds, as long as it differs from the reported one. It doesn't tell when the finger is lifted. If the
    /// reported position is always slightly off, it keeps on sending, and silence means that the finger was lifted.
    /// </summary>
    private async ValueTask<EntityCommandResult> SeekAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string entityId,
        int position,
        CancellationToken cancellationToken)
    {
        var baseEntityId = entityId.AsMemory().GetBaseIdentifier().ToString();
        if (!_mediaTrackers.TryGetValue(baseEntityId, out var tracker))
            return EntityCommandResult.Failure;

        ReportedMedia media;
        ReportedMedia? previous;
        lock (tracker.Lock)
        {
            if (tracker.Reported is not { Duration: > 0 } reported)
                return EntityCommandResult.Failure;

            position = Math.Clamp(position, 0, reported.Duration);
            if (tracker.PendingSeek is not null)
            {
                tracker.SeekMoved = tracker.SeekMoved || position != tracker.SeekTarget;
                tracker.PendingSeek.Cancel();
            }
            else
            {
                // The finger can already rest on the slider when the next position is reported.
                tracker.SeekMoved = Math.Abs(position - reported.Position) > UnmovedToleranceSeconds
                    && Math.Abs(position - tracker.PreviousPosition) > UnmovedToleranceSeconds;
            }

            tracker.SeekTarget = position;
            var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            tracker.PendingSeek = pending;
            _ = SeekAfterDelayAsync(socket, wsId, baseEntityId, entityId, tracker, pending);

            if (!tracker.SeekMoved)
                return EntityCommandResult.Other;

            media = reported with { Position = position < reported.Duration ? position + 1 : Math.Max(0, position - 3) };
            if (media == reported)
                return EntityCommandResult.Other;

            previous = reported;
            tracker.Reported = media;
        }

        await SendMediaAsync(socket, wsId, entityId, media, previous, cancellationToken);
        return EntityCommandResult.Other;
    }

    private async Task SeekAfterDelayAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string baseEntityId,
        string entityId,
        MediaTracker tracker,
        CancellationTokenSource pending)
    {
        using (pending)
        {
            var cancellationToken = pending.Token;
            try
            {
                await Task.Delay(SeekDelay, cancellationToken);
                string packageName;
                int target;
                ReportedMedia? previous;
                ReportedMedia media;
                lock (tracker.Lock)
                {
                    if (!ReferenceEquals(tracker.PendingSeek, pending))
                        return;

                    tracker.PendingSeek = null;
                    if (!tracker.SeekMoved || tracker.Reported is not { Duration: > 0 } reported)
                        return;

                    packageName = tracker.PackageName;
                    target = tracker.SeekTarget;
                    previous = reported;
                    media = reported with { Position = target };
                    tracker.Reported = media;
                    tracker.PreviousPosition = target;
                    tracker.LastSeek = Stopwatch.GetTimestamp();
                }

                await SendMediaAsync(socket, wsId, entityId, media, previous, cancellationToken);
                var holder = await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken);
                if (holder is null)
                    return;

                _logger.SeekingMedia(baseEntityId, packageName, target);
                var lines = await ExecuteHelperAsync(
                    holder, string.Create(CultureInfo.InvariantCulture, $"uc.adbtv.MediaSession seek {packageName} {target * 1000L}"), cancellationToken);
                var isDone = lines?.Exists(static line => line.StartsWith("ok", StringComparison.Ordinal)) == true;

                lock (tracker.Lock)
                    tracker.LastSeek = isDone ? Stopwatch.GetTimestamp() : null;
            }
            catch (OperationCanceledException)
            {
                // another position was chosen, or the Remote disconnected
            }
            catch (Exception e)
            {
                _logger.FailedToSeekMedia(e, baseEntityId);
                lock (tracker.Lock)
                    tracker.LastSeek = null;
            }
            finally
            {
                // Still set if the Remote disconnected while waiting. The position would be held forever then.
                lock (tracker.Lock)
                {
                    if (ReferenceEquals(tracker.PendingSeek, pending))
                        tracker.PendingSeek = null;
                }
            }
        }
    }
}
