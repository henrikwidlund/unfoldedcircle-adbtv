using System.Diagnostics.CodeAnalysis;

using UnfoldedCircle.Models.Events;

namespace UnfoldedCircle.AdbTv.WebSocket;

/// <summary>What the Remote was told last. Nothing playing is reported as zero.</summary>
/// <param name="Playback"><see cref="State.On"/> if nothing plays.</param>
/// <param name="PositionUpdatedAt">When the position was valid, or <see langword="null"/> if that is not known.</param>
internal readonly record struct ReportedMedia(string Title, int Duration, int Position, State Playback, DateTimeOffset? PositionUpdatedAt);

/// <param name="Previous"><see langword="null"/> if everything has to be sent.</param>
internal readonly record struct MediaUpdate(ReportedMedia Media, ReportedMedia? Previous);

/// <summary>
/// Everything the driver remembers about the media of one device, and the logic behind the touch slider: waiting for the
/// finger, holding the position, and dropping a choice when other media starts. Knows nothing about the device or the socket.
/// </summary>
/// <remarks>
/// While a finger is on the touch slider, the Remote compares the chosen position with the reported one every 0.2 seconds and
/// sends it if they differ. It doesn't tell when the finger is lifted. This can be seen in the source of the user interface
/// (<c>updateDataTimer</c> in <c>TouchSliderSeek.qml</c> of unfoldedcircle/remote-ui) and in the commands a Remote 3 sent. So
/// the driver never reports exactly the chosen position: then the Remote keeps on sending, and silence means that the finger
/// was lifted.
/// </remarks>
internal sealed class EntityMediaState(TimeProvider timeProvider)
{
    /// <summary>After lifting the finger. Touching the slider again in the meantime continues choosing.</summary>
    public static readonly TimeSpan SeekDelay = TimeSpan.FromSeconds(1.5);

    /// <summary>For this long the app can still announce the old position. It ends early if the app announces the new one.</summary>
    private static readonly TimeSpan SeekHoldTime = TimeSpan.FromSeconds(4);

    /// <summary>
    /// The duration can change without a new title, for example after an advertisement. Counted in polls, so the load
    /// on the device follows the polling interval.
    /// </summary>
    private const int DurationCheckPolls = 12;

    /// <summary>
    /// The Remote also sends a position if a finger only rests on the slider while the media goes on. That's the position from
    /// when the slider was touched, not a choice. It is behind by up to a second until the first command, plus the time the
    /// command and the last report were on their way, and both sides round to seconds. Three seconds cover that.
    /// </summary>
    private const int UnmovedToleranceSeconds = 3;

    /// <summary>Apps don't always seek to the exact second.</summary>
    private const int SeekToleranceSeconds = 3;

    /// <summary>
    /// Reported instead of one second more if the end is chosen, because there is nothing after it. The Remote moves the
    /// position on by itself while playing, so this is also how long a finger can rest there before both are the same.
    /// </summary>
    private const int DistanceFromEndSeconds = 30;

    private readonly Lock _lock = new();

    private string? _packageName;
    private string _description = string.Empty;
    private string _title = string.Empty;
    private int _duration;
    private int _position;
    private State _playback = State.On;
    private DateTimeOffset _positionUpdatedAt;
    private long _positionTimestamp;

    private int _pollsUntilDurationCheck;

    /// <summary>
    /// Polls to wait if the duration is missing or too short. An app that is still loading announces it soon, others
    /// never do. So the wait doubles every time. Zero while the duration is fine.
    /// </summary>
    private int _durationRetryPolls;

    private ReportedMedia? _reported;
    private long _reportedTimestamp;
    private int _shownBeforeReport;

    private int _choiceId;
    private bool _isChoosing;
    private bool _hasMoved;
    private int _target;
    private long? _lastSeek;

    /// <summary>Whether the device has been asked if it allows seeking. Only once, if it could not tell.</summary>
    public bool IsAccessChecked { get; set; }

    /// <summary>Taken while an update is created and sent, so the Remote gets the updates in the order they were created.</summary>
    public SemaphoreSlim SendOrder { get; } = new(1, 1);

    public ReportedMedia? Reported
    {
        get
        {
            lock (_lock)
                return _reported;
        }
    }

    public bool IsChoosing
    {
        get
        {
            lock (_lock)
                return _isChoosing;
        }
    }

    /// <summary>While choosing and right after seeking, the position on the device is not the one to show.</summary>
    private bool HoldsPosition => _isChoosing
        || (_lastSeek is { } lastSeek && timeProvider.GetElapsedTime(lastSeek) < SeekHoldTime);

    /// <summary>What the Remote shows right now. It moves the position on by itself while playing.</summary>
    private int ShownPosition => _reported switch
    {
        { Playback: State.Playing } playing => (int)Math.Min(playing.Duration, playing.Position + timeProvider.GetElapsedTime(_reportedTimestamp).TotalSeconds),
        { } reported => reported.Position,
        _ => 0
    };

    /// <summary>Takes over the session of the app in front. Returns <see langword="true"/> if its duration has to be read.</summary>
    /// <param name="age">Time since the session was read from the device.</param>
    public bool SetSession(string packageName, in MediaSession session, TimeSpan age)
    {
        lock (_lock)
        {
            if (IsSameMedia(packageName, session))
            {
                _pollsUntilDurationCheck--;
            }
            else
            {
                StartNewMedia(packageName, session.Description.ToString());
            }

            SetPosition(session, age);
            return _pollsUntilDurationCheck <= 0 || (_durationRetryPolls == 0 && _position > _duration);
        }
    }

    /// <summary>The app in front plays nothing, or no app is in front.</summary>
    public void ClearSession()
    {
        lock (_lock)
        {
            if (_packageName is not null)
                StartNewMedia(null, string.Empty);

            _playback = State.On;
        }
    }

    public void SetDuration(int duration, string title)
    {
        lock (_lock)
        {
            _duration = duration;
            _title = title;
            var isUsable = duration > 0 && _position <= duration;
            _durationRetryPolls = isUsable ? 0 : Math.Clamp(_durationRetryPolls * 2, 1, DurationCheckPolls);
            _pollsUntilDurationCheck = isUsable ? DurationCheckPolls : _durationRetryPolls;
        }
    }

    /// <summary>What to send after a poll, or <see langword="null"/> if nothing changed.</summary>
    public MediaUpdate? GetUpdate(bool force)
    {
        lock (_lock)
        {
            ReportedMedia media;
            var timestamp = timeProvider.GetTimestamp();
            if (HasReachedTarget())
                _lastSeek = null;

            if (_packageName is null || _duration == 0)
            {
                media = new ReportedMedia(string.Empty, 0, 0, _playback, null);
            }
            else if (HoldsPosition && _reported is { } held)
            {
                media = new ReportedMedia(_title, _duration, held.Position, _isChoosing ? _playback : WhileLoading(_playback), null);
            }
            else
            {
                media = new ReportedMedia(_title, _duration, Math.Min(_position, _duration), _playback, _positionUpdatedAt);
                timestamp = _positionTimestamp;
            }

            // The same position is still valid while paused, whenever it was read.
            if (!force && _reported is { } reported && media == reported with { PositionUpdatedAt = media.PositionUpdatedAt })
                return null;

            return Report(media, timestamp, force);
        }
    }

    /// <summary>
    /// Remembers the position the Remote sent. If <see cref="TryTakeChoice"/> is called after <see cref="SeekDelay"/>, it
    /// tells whether this was the last one. Returns <see langword="false"/> if there is nothing to seek in.
    /// </summary>
    /// <param name="update">What to send, or <see langword="null"/> if the Remote already has it.</param>
    public bool TryChoose(int position, out int choiceId, out MediaUpdate? update)
    {
        lock (_lock)
        {
            choiceId = 0;
            update = null;
            if (_reported is not { Duration: > 0 } reported)
                return false;

            position = Math.Clamp(position, 0, reported.Duration);
            // The finger can already rest on the slider when the next position is reported.
            _hasMoved = _isChoosing
                ? _hasMoved || position != _target
                : Math.Abs(position - ShownPosition) > UnmovedToleranceSeconds && Math.Abs(position - _shownBeforeReport) > UnmovedToleranceSeconds;
            _isChoosing = true;
            _target = position;
            choiceId = ++_choiceId;
            if (!_hasMoved)
                return true;

            // Never exactly the chosen position, see the remarks of this class.
            var media = reported with
            {
                Position = position < reported.Duration ? position + 1 : Math.Max(0, position - DistanceFromEndSeconds),
                PositionUpdatedAt = null
            };
            if (media.Position != reported.Position)
                update = Report(media, timeProvider.GetTimestamp());

            return true;
        }
    }

    /// <summary>
    /// The finger was lifted. Returns <see langword="false"/> if another position was chosen since, if the finger did not move,
    /// or if other media started.
    /// </summary>
    public bool TryTakeChoice(int choiceId, [NotNullWhen(true)] out string? packageName, out MediaUpdate update)
    {
        lock (_lock)
        {
            packageName = null;
            update = default;
            if (!_isChoosing || choiceId != _choiceId)
                return false;

            _isChoosing = false;
            if (!_hasMoved || _packageName is null || _reported is not { Duration: > 0 } reported)
                return false;

            packageName = _packageName;
            update = Report(
                reported with { Position = _target, Playback = WhileLoading(reported.Playback), PositionUpdatedAt = null },
                timeProvider.GetTimestamp());
            _shownBeforeReport = _target;
            _lastSeek = timeProvider.GetTimestamp();
            return true;
        }
    }

    /// <summary>Without success, the next poll reports the position on the device again.</summary>
    public void SeekCompleted(bool isDone)
    {
        lock (_lock)
        {
            // Not set anymore if other media started in the meantime. The position of the seek must not be held for that.
            if (_lastSeek is not null)
                _lastSeek = isDone ? timeProvider.GetTimestamp() : null;
        }
    }

    /// <summary>
    /// Takes over the session while the app loads the new position. Returns <see langword="false"/> if there is nothing more
    /// to wait for: the app plays or is paused there, another position was chosen, or other media started.
    /// </summary>
    /// <param name="update">What to send, or <see langword="null"/> if nothing changed.</param>
    public bool IsLoading(int choiceId, string packageName, in MediaSession session, TimeSpan age, out MediaUpdate? update)
    {
        lock (_lock)
        {
            update = null;
            if (choiceId != _choiceId || !IsSameMedia(packageName, session))
                return false;

            SetPosition(session, age);
            update = GetUpdate(false);
            return _playback is State.Buffering || HoldsPosition;
        }
    }

    /// <summary>Drops this choice if it is still waiting. Without an ID, drops any, and ends waiting for the app to load.</summary>
    public void DropChoice(int? choiceId = null)
    {
        lock (_lock)
        {
            if (choiceId is null)
                _choiceId++;
            else if (choiceId != _choiceId)
                return;

            _isChoosing = false;
        }
    }

    /// <summary>
    /// The Remote moves the position on while playing. The app still has to load the new one, which can take some seconds, so
    /// the Remote would be ahead by that time.
    /// </summary>
    private static State WhileLoading(State playback) => playback is State.Playing ? State.Buffering : playback;

    private bool HasReachedTarget() => !_isChoosing && _lastSeek is { } lastSeek
        && _position >= _target - SeekToleranceSeconds
        && _position <= _target + SeekToleranceSeconds + timeProvider.GetElapsedTime(lastSeek).TotalSeconds;

    private bool IsSameMedia(string packageName, in MediaSession session)
        => packageName.Equals(_packageName, StringComparison.Ordinal) && session.Description.SequenceEqual(_description);

    private void SetPosition(in MediaSession session, TimeSpan age)
    {
        _playback = session.State switch
        {
            PlaybackState.Paused => State.Paused,
            PlaybackState.Playing => State.Playing,
            // Also for fast forward and rewind: while playing, the Remote would move the position on at normal speed.
            _ => State.Buffering
        };
        _position = (int)Math.Clamp(session.PositionMs / 1000, 0, int.MaxValue);
        // The position is reported in seconds. While playing, the full second was reached a moment earlier.
        if (_playback is State.Playing)
            age += TimeSpan.FromMilliseconds(session.PositionMs % 1000);

        _positionUpdatedAt = timeProvider.GetUtcNow() - age;
        _positionTimestamp = timeProvider.GetTimestamp() - (long)(age.TotalSeconds * timeProvider.TimestampFrequency);
    }

    private void StartNewMedia(string? packageName, string description)
    {
        _packageName = packageName;
        _description = description;
        _title = string.Empty;
        _duration = 0;
        _pollsUntilDurationCheck = 0;
        _durationRetryPolls = 0;
        _isChoosing = false;
        _lastSeek = null;
    }

    private MediaUpdate Report(in ReportedMedia media, long timestamp, bool force = false)
    {
        var update = new MediaUpdate(media, force ? null : _reported);
        _shownBeforeReport = _reported is null ? media.Position : ShownPosition;
        _reported = media;
        _reportedTimestamp = timestamp;
        return update;
    }
}
