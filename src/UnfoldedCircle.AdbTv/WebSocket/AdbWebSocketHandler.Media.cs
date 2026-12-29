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

    private readonly ConcurrentDictionary<string, MediaTracker> _mediaTrackers = new(StringComparer.OrdinalIgnoreCase);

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
        string entityId,
        MediaTracker tracker,
        AdbTvClientHolder? holder,
        string? foregroundPackage,
        bool forceEmit,
        CancellationToken cancellationToken)
    {
        if (!AppNamesHelper.IsAvailable)
            return;

        var session = holder is null || foregroundPackage is null
            ? null
            : MediaSession.Parse((await holder.Connection.ExecuteAsync(MediaSession.Command, cancellationToken)).Stdout, foregroundPackage);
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
            var (duration, title) = MediaSession.ParseDuration(
                await ExecuteHelperAsync(holder!, $"uc.adbtv.MediaSession duration {session!.PackageName}", cancellationToken));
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
        if (!_mediaTrackers.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(entityId.AsSpan().GetBaseIdentifier(), out var tracker))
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
            _ = SeekAfterDelayAsync(socket, wsId, entityId, tracker, pending);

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

                _logger.SeekingMedia(entityId, packageName, target);
                var output = await ExecuteHelperAsync(
                    holder, string.Create(CultureInfo.InvariantCulture, $"uc.adbtv.MediaSession seek {packageName} {target * 1000L}"), cancellationToken);
                var isDone = output is not null && output.StartsWith("ok", StringComparison.Ordinal);

                lock (tracker.Lock)
                    tracker.LastSeek = isDone ? Stopwatch.GetTimestamp() : null;
            }
            catch (OperationCanceledException)
            {
                // another position was chosen, or the Remote disconnected
            }
            catch (Exception e)
            {
                _logger.FailedToSeekMedia(e, entityId);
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
