using UnfoldedCircle.AdbTv.WebSocket;
using UnfoldedCircle.Models.Events;

namespace UnfoldedCircle.AdbTv.Tests;

public class EntityMediaStateTests
{
    private const string Package = "com.example.player";
    private const int Duration = 3000;

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now.Ticks;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(double seconds) => _now += TimeSpan.FromSeconds(seconds);
    }

    private readonly ManualTimeProvider _time = new();
    private readonly EntityMediaState _state;

    public EntityMediaStateTests() => _state = new EntityMediaState(_time);

    /// <summary>One poll, as the handler does it.</summary>
    private MediaUpdate? Poll(double position, string state = "PLAYING(3)", string title = "Film", int duration = Duration, double age = 0)
    {
        MediaSession.TryParse(Output(position, state, title, 1), Package, out var session);
        if (_state.SetSession(Package, session, TimeSpan.FromSeconds(age)))
            _state.SetDuration(duration, title);

        return _state.GetUpdate(false);
    }

    private bool IsLoading(int id, double position, string state, out MediaUpdate? update, string title = "Film", int speed = 1)
    {
        MediaSession.TryParse(Output(position, state, title, speed), Package, out var session);
        return _state.IsLoading(id, Package, session, TimeSpan.Zero, out update);
    }

    private static string Output(double position, string state, string title, int speed)
        => $"""
            package={Package}
            state=PlaybackState [state={state}, position={(long)(position * 1000)}, buffered position=0, speed={speed}.0, updated=0, actions=256, error=null]
            metadata: size=4, description={title}, null, null
            """.Replace('[', '{').Replace(']', '}');

    private (int Id, MediaUpdate? Update) Choose(int position)
        => _state.TryChoose(position, out var id, out var update) ? (id, update) : throw new InvalidOperationException("nothing to seek in");

    private int? Take(int id) => _state.TryTakeChoice(id, out _, out var update) ? update.Media.Position : null;

    [Test]
    public async Task FirstPollReportsEverything()
    {
        var update = Poll(100);
        await Assert.That(update!.Value.Previous).IsNull();
        await Assert.That(update.Value.Media).IsEqualTo(new ReportedMedia("Film", Duration, 100, State.Playing, _time.GetUtcNow()));
    }

    [Test]
    public async Task PositionIsReportedWithTheTimeItWasValid()
    {
        // Read 0.3 seconds ago, and the full second was reached 0.25 seconds before that.
        var update = Poll(100.25, age: 0.3);
        await Assert.That(update!.Value.Media.Position).IsEqualTo(100);
        await Assert.That(update.Value.Media.PositionUpdatedAt).IsEqualTo(_time.GetUtcNow() - TimeSpan.FromSeconds(0.55));
    }

    [Test]
    [Arguments("PLAYING(3)", State.Playing)]
    [Arguments("3", State.Playing)]
    [Arguments("FAST_FORWARDING(4)", State.Buffering)]
    [Arguments("PAUSED(2)", State.Paused)]
    [Arguments("2", State.Paused)]
    [Arguments("BUFFERING(6)", State.Buffering)]
    public async Task PlaybackIsReported(string state, State expected)
        => await Assert.That(Poll(100, state)!.Value.Media.Playback).IsEqualTo(expected);

    [Test]
    public async Task NothingIsReportedWhilePaused()
    {
        Poll(100, "PAUSED(2)");
        _time.Advance(5);
        await Assert.That(Poll(100, "PAUSED(2)")).IsNull();
    }

    [Test]
    public async Task ContinuingAtTheSamePositionIsReportedWithANewTime()
    {
        Poll(100, "PAUSED(2)");
        _time.Advance(60);
        var update = Poll(100);
        await Assert.That(update!.Value.Media.Playback).IsEqualTo(State.Playing);
        await Assert.That(update.Value.Media.PositionUpdatedAt).IsEqualTo(_time.GetUtcNow());
    }

    [Test]
    public async Task NothingPlayingIsReportedOnceAsZero()
    {
        Poll(100);
        _state.ClearSession();
        await Assert.That(_state.GetUpdate(false)!.Value.Media).IsEqualTo(new ReportedMedia(string.Empty, 0, 0, State.On, null));
        await Assert.That(_state.GetUpdate(false)).IsNull();
    }

    [Test]
    public async Task ForceReportsAgain()
    {
        Poll(100, "PAUSED(2)");
        await Assert.That(_state.GetUpdate(true)!.Value.Previous).IsNull();
    }

    [Test]
    public async Task PlaybackWithoutADurationIsReportedButCannotSeek()
    {
        var update = Poll(100, duration: 0);
        await Assert.That(update!.Value.Media).IsEqualTo(new ReportedMedia(string.Empty, 0, 0, State.Playing, null));
        await Assert.That(_state.TryChoose(500, out _, out _)).IsFalse();
    }

    [Test]
    public async Task OnlyTheLastChoiceSeeks()
    {
        Poll(100);
        var first = Choose(500).Id;
        _time.Advance(0.2);
        var second = Choose(900).Id;
        await Assert.That(Take(first)).IsNull();
        await Assert.That(_state.IsChoosing).IsTrue();
        await Assert.That(Take(second)).IsEqualTo(900);
        await Assert.That(_state.IsChoosing).IsFalse();
        await Assert.That(Take(second)).IsNull();
    }

    [Test]
    [Arguments(500)]
    [Arguments(Duration - 1)]
    [Arguments(Duration)]
    public async Task WhileTheFingerRestsTheReportedPositionNeverMatches(int target)
    {
        Poll(100);
        var reported = Choose(target).Update!.Value.Media;
        // The Remote moves the reported position on by itself, up to the duration.
        for (var seconds = 0; seconds < 20; seconds++)
            await Assert.That(Math.Min(reported.Position + seconds, Duration)).IsNotEqualTo(target);

        await Assert.That(reported.PositionUpdatedAt).IsNull();
        // The Remote keeps on sending the same position. It already has the answer.
        await Assert.That(Choose(target).Update).IsNull();
    }

    [Test]
    public async Task ChoosingTheEndOfAShortVideo()
    {
        Poll(3, duration: 20);
        await Assert.That(Choose(20).Update!.Value.Media.Position).IsEqualTo(0);
        await Assert.That(Choose(99).Update).IsNull();
        await Assert.That(Take(Choose(99).Id)).IsEqualTo(20);
    }

    [Test]
    public async Task RestingFingerIsNoChoice()
    {
        Poll(100);
        _time.Advance(20);
        // Touched at 120 seconds. The Remote moves on to 121 and then sends the position from the touch.
        _time.Advance(1);
        var (id, update) = Choose(120);
        await Assert.That(update).IsNull();
        for (var i = 0; i < 50; i++)
        {
            _time.Advance(0.2);
            id = Choose(120).Id;
        }

        await Assert.That(Take(id)).IsNull();
        await Assert.That(_state.IsChoosing).IsFalse();
    }

    [Test]
    public async Task FingerRestingDuringAReportIsNoChoice()
    {
        // Paused, so the Remote does not move the position on: it only differs after the next report.
        Poll(100, "PAUSED(2)");
        Poll(200, "PAUSED(2)");
        await Assert.That(Take(Choose(100).Id)).IsNull();
    }

    [Test]
    public async Task MovingAfterRestingIsAChoice()
    {
        Poll(100);
        Choose(100);
        await Assert.That(Take(Choose(101).Id)).IsEqualTo(101);
    }

    [Test]
    public async Task PositionIsHeldWhileChoosingAndRightAfterSeeking()
    {
        Poll(100);
        var id = Choose(900).Id;
        _time.Advance(1.5);
        await Assert.That(Poll(101.5)).IsNull();
        await Assert.That(Take(id)).IsEqualTo(900);

        // The app still announces the old position, first while it loads and then after the seek is done.
        _time.Advance(0.5);
        await Assert.That(Poll(102)).IsNull();
        _state.SeekCompleted(true);
        _time.Advance(3.9);
        await Assert.That(Poll(103)).IsNull();
        await Assert.That(Poll(904)!.Value.Media.Position).IsEqualTo(904);
    }

    [Test]
    public async Task HeldPositionHasNoTimeIfPlaybackChanges()
    {
        Poll(100);
        Take(Choose(900).Id);
        var update = Poll(100, "PAUSED(2)");
        await Assert.That(update!.Value.Media).IsEqualTo(new ReportedMedia("Film", Duration, 900, State.Paused, null));
    }

    [Test]
    public async Task RemoteDoesNotCountWhileTheAppLoads()
    {
        Poll(100);
        var id = Choose(900).Id;
        _state.TryTakeChoice(id, out _, out var update);
        await Assert.That(update.Media).IsEqualTo(new ReportedMedia("Film", Duration, 900, State.Buffering, null));
        _state.SeekCompleted(true);

        // The app has not noticed yet, then it loads. The Remote already shows that.
        _time.Advance(1);
        await Assert.That(IsLoading(id, 101, "PLAYING(3)", out var unchanged)).IsTrue();
        await Assert.That(unchanged).IsNull();
        _time.Advance(1);
        await Assert.That(IsLoading(id, 900, "PLAYING(3)", out unchanged, speed: 0)).IsTrue();
        await Assert.That(unchanged).IsNull();

        // It has been playing for 0.4 seconds.
        _time.Advance(1);
        await Assert.That(IsLoading(id, 900.4, "PLAYING(3)", out var playing)).IsFalse();
        await Assert.That(playing!.Value.Media)
            .IsEqualTo(new ReportedMedia("Film", Duration, 900, State.Playing, _time.GetUtcNow() - TimeSpan.FromSeconds(0.4)));
    }

    [Test]
    public async Task SeekingWhilePausedStaysPaused()
    {
        Poll(100, "PAUSED(2)");
        var id = Choose(900).Id;
        _state.TryTakeChoice(id, out _, out var update);
        await Assert.That(update.Media.Playback).IsEqualTo(State.Paused);
        _state.SeekCompleted(true);
        await Assert.That(IsLoading(id, 900, "PAUSED(2)", out _)).IsFalse();
    }

    [Test]
    public async Task AppThatEndsSomewhereElseIsShownAfterTheHoldTime()
    {
        Poll(100);
        var id = Choose(900).Id;
        Take(id);
        _state.SeekCompleted(true);
        await Assert.That(IsLoading(id, 890, "PLAYING(3)", out _)).IsTrue();
        _time.Advance(4);
        await Assert.That(IsLoading(id, 894, "PLAYING(3)", out var update)).IsFalse();
        await Assert.That(update!.Value.Media.Position).IsEqualTo(894);
    }

    [Test]
    public async Task WaitingForTheAppEndsWithTheNextChoiceOtherMediaOrUnsubscribing()
    {
        Poll(100);
        var id = Choose(900).Id;
        Take(id);
        await Assert.That(IsLoading(id, 5, "PLAYING(3)", out var update, title: "Next film")).IsFalse();
        await Assert.That(update).IsNull();
        var next = Choose(1200).Id;
        await Assert.That(IsLoading(id, 900, "PLAYING(3)", out update)).IsFalse();
        await Assert.That(update).IsNull();
        Take(next);
        _state.DropChoice();
        await Assert.That(IsLoading(next, 1200, "PLAYING(3)", out update)).IsFalse();
        await Assert.That(update).IsNull();
    }

    [Test]
    public async Task FailedSeekShowsTheRealPositionAgain()
    {
        Poll(100);
        Take(Choose(900).Id);
        _state.SeekCompleted(false);
        await Assert.That(Poll(102)!.Value.Media.Position).IsEqualTo(102);
    }

    [Test]
    public async Task NewMediaDropsTheChoice()
    {
        Poll(100);
        var id = Choose(900).Id;
        var update = Poll(5, title: "Next film", duration: 60);
        await Assert.That(update!.Value.Media.Position).IsEqualTo(5);
        await Assert.That(update.Value.Media.Duration).IsEqualTo(60);
        await Assert.That(Take(id)).IsNull();
    }

    [Test]
    public async Task SeekThatEndsAfterNewMediaStartedHoldsNothing()
    {
        Poll(100);
        Take(Choose(900).Id);
        await Assert.That(Poll(5, title: "Next film")!.Value.Media.Position).IsEqualTo(5);
        _state.SeekCompleted(true);
        _time.Advance(1);
        await Assert.That(Poll(6, title: "Next film")!.Value.Media.Position).IsEqualTo(6);
    }

    [Test]
    public async Task DroppedChoiceDoesNotSeek()
    {
        Poll(100);
        var first = Choose(500).Id;
        var second = Choose(900).Id;
        _state.DropChoice(first);
        await Assert.That(_state.IsChoosing).IsTrue();
        _state.DropChoice();
        await Assert.That(Take(second)).IsNull();
        await Assert.That(Poll(105)!.Value.Media.Position).IsEqualTo(105);
    }

    [Test]
    public async Task MissingDurationIsAskedForLessAndLessOften()
    {
        var asked = 0;
        for (var poll = 0; poll < 40; poll++)
        {
            if (Read())
            {
                asked++;
                _state.SetDuration(0, string.Empty);
            }
        }

        // After 1, 2, 4, 8 and then every 12 polls
        await Assert.That(asked).IsEqualTo(7);

        bool Read()
        {
            const string output = "package=com.example.player\nstate=PlaybackState {state=3, position=1000, actions=256, x\nmetadata: description=Live\n";
            return MediaSession.TryParse(output, Package, out var session) && _state.SetSession(Package, session, TimeSpan.Zero);
        }
    }

    [Test]
    [Arguments("FAST_FORWARDING(4)")]
    [Arguments("REWINDING(5)")]
    [Arguments("5")]
    public async Task PositionStandsStillWhileWinding(string state)
    {
        Poll(100);
        _time.Advance(5);
        var media = Poll(80, state)!.Value.Media;
        await Assert.That(media.Playback).IsEqualTo(State.Buffering);
        await Assert.That(media.Position).IsEqualTo(80);

        _time.Advance(5);
        await Assert.That(Poll(60, state)!.Value.Media.Position).IsEqualTo(60);
        await Assert.That(Poll(60)!.Value.Media.Playback).IsEqualTo(State.Playing);
    }
}
