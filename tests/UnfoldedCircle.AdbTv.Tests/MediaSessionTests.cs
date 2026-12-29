using UnfoldedCircle.AdbTv.WebSocket;

namespace UnfoldedCircle.AdbTv.Tests;

public class MediaSessionTests
{
    // Google TV Streamer, Android 14. Custom actions shortened, title replaced.
    private const string PausedOutput = """
        499253.43 1806443.63
              package=com.spotify.tv.android
              state=PlaybackState {state=PAUSED(2), position=279439, buffered position=0, speed=0.0, updated=482029095, actions=241660, custom actions=[Action:mName='Radio starten, mIcon=2131232986, mExtras=Bundle[EMPTY_PARCEL]], active item id=0, error=null}
              metadata: size=24, description=Title, Artist, Album
              package=com.google.android.bluetooth
              state=PlaybackState {state=ERROR(7), position=0, buffered position=0, speed=0.0, updated=36112, actions=0, custom actions=[], active item id=-1, error=Bluetooth-Audio-Verbindung aufgehoben}
              metadata: null
        """;

    private static string Playing(string state, int actions) => $$"""
        1000.50 4000.00
              package=com.example.player
              state=PlaybackState {state={{state}}, position=161000, buffered position=0, speed=1.0, updated=990500, actions={{actions}}, custom actions=[], active item id=-1, error=null}
              metadata: size=4, description=Film, null, null
        """;

    [Test]
    public async Task PausedPositionStandsStill()
        => await Assert.That(MediaSession.Parse(PausedOutput, "com.spotify.tv.android"))
            .IsEqualTo(new MediaSession("com.spotify.tv.android", "description=Title, Artist, Album", 279439));

    [Test]
    public async Task PlayingPositionMovesOnWithTheClock()
        => await Assert.That(MediaSession.Parse(Playing("PLAYING(3)", 256), "com.example.player")!.PositionMs).IsEqualTo(171000);

    [Test]
    [Arguments("STOPPED(1)", 256)]
    [Arguments("ERROR(7)", 256)]
    [Arguments("CONNECTING(8)", 256)]
    [Arguments("PLAYING(3)", 15)]
    public async Task NoSessionWithoutAPositionToSeekTo(string state, int actions)
        => await Assert.That(MediaSession.Parse(Playing(state, actions), "com.example.player")).IsNull();

    [Test]
    [Arguments("com.google.android.bluetooth")]
    [Arguments("com.example.other")]
    public async Task OtherAppsAreIgnored(string packageName)
        => await Assert.That(MediaSession.Parse(PausedOutput, packageName)).IsNull();

    [Test]
    public async Task DurationAndTitleAreRead()
        => await Assert.That(MediaSession.ParseDuration("3000500\tFilm\n")).IsEqualTo((3000, "Film"));

    [Test]
    [Arguments("")]
    [Arguments("no duration")]
    [Arguments("-1\tLive")]
    public async Task NoDurationIsZero(string output)
        => await Assert.That(MediaSession.ParseDuration(output)).IsEqualTo((0, string.Empty));
}
