using UnfoldedCircle.AdbTv.WebSocket;

namespace UnfoldedCircle.AdbTv.Tests;

public class AndroidOutputParserTests
{
    // Google TV Streamer, Android 14
    private const string GoogleTvForeground =
        "    topResumedActivity=ActivityRecord{f91518c u0 com.google.android.youtube.tv/com.google.android.apps.youtube.tv.activity.MainActivity t2958}\n";

    // Fire TV, Android 11. The three dots stand for the hash, which was left out in the report of this line.
    private const string FireTvForeground =
        "    mResumedActivity: ActivityRecord{... u0 com.amazon.tv.launcher/.ui.HomeActivity_vNext t1516}\n";

    // Google TV Streamer, Android 14, with Projectivy Launcher installed
    private const string GoogleTvHomeScreens = """
        4 activities found:
          Activity #0:
            priority=2 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.google.android.apps.tv.launcherx/.home.HomeActivity
          Activity #1:
            priority=1 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.google.android.tungsten.setupwraith/.RecoveryActivity
          Activity #2:
            priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.spocky.projengmenu/.ui.home.MainActivity
          Activity #3:
            priority=-1000 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.android.tv.settings/.system.FallbackHome
        """;

    // Fire TV, Android 11
    private const string FireTvHomeScreens = """
        3 activities found:
          Activity #0:
            priority=950 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.amazon.tv.launcher/.ui.HomeActivity_vNext
          Activity #1:
            priority=1 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.amazon.firehomestarter/.HomeStarterActivity
          Activity #2:
            priority=-1000 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.amazon.tv.settings.v2/.system.FallbackHome
        """;

    // Google TV Streamer, Android 14, shortened. The overlay is from a Fire TV: it has no entry in any launcher.
    private const string Packages = """
        package:de.swr.avp.ard.tv
        package:com.google.android.youtube.tv
        package:com.amazon.tv.legal.notices.overlay.localisation.common
        2 activities found:
          Activity #0:
            priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.android.vending/com.google.android.finsky.tvmainactivity.TvMainActivity
          Activity #1:
            priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.google.android.youtube.tv/com.google.android.apps.youtube.tv.activity.ShellActivity
        3 activities found:
          Activity #0:
            priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.android.tv.settings/.MainSettings
          Activity #1:
            priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            com.google.android.youtube.tv/com.google.android.apps.youtube.tv.activity.ShellActivity
          Activity #2:
            priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true
            de.swr.avp.ard.tv/.TvActivity
        """;

    [Test]
    public async Task ForegroundPackageIsFoundOnGoogleTv()
        => await Assert.That(AndroidOutputParser.ParseForegroundPackage(GoogleTvForeground)).IsEqualTo("com.google.android.youtube.tv");

    [Test]
    public async Task ForegroundPackageIsFoundOnFireTv()
        => await Assert.That(AndroidOutputParser.ParseForegroundPackage(FireTvForeground)).IsEqualTo("com.amazon.tv.launcher");

    [Test]
    // Screen saver, settings (part of the launcher on Fire OS) and an HDMI input
    [Arguments("    mResumedActivity: ActivityRecord{a32b122 u0 com.amazon.tv.ftvambient/.MainActivity t1538}", "com.amazon.tv.ftvambient")]
    [Arguments("    mResumedActivity: ActivityRecord{30740f5 u0 com.amazon.tv.launcher/.ui.MainSettingsActivity t1537}", "com.amazon.tv.launcher")]
    [Arguments("    mResumedActivity: ActivityRecord{... u0 com.amazon.tv.inputpreference.service/com.amazon.tv.inputpreference.player.PassthroughPlayerActivity t1}", "com.amazon.tv.inputpreference.service")]
    public async Task ForegroundPackageOfFireTvSystemApps(string output, string packageName)
        => await Assert.That(AndroidOutputParser.ParseForegroundPackage(output)).IsEqualTo(packageName);

    [Test]
    public async Task FirstForegroundPackageWins()
        => await Assert.That(AndroidOutputParser.ParseForegroundPackage(FireTvForeground + GoogleTvForeground)).IsEqualTo("com.amazon.tv.launcher");

    [Test]
    public async Task LineWithoutActivityIsSkipped()
        => await Assert.That(AndroidOutputParser.ParseForegroundPackage("    mResumedActivity: null\n" + FireTvForeground)).IsEqualTo("com.amazon.tv.launcher");

    [Test]
    [Arguments("")]
    [Arguments("\n")]
    [Arguments("    topResumedActivity=null\n")]
    [Arguments("/")]
    public async Task NoForegroundPackageWithoutActivity(string output)
        => await Assert.That(AndroidOutputParser.ParseForegroundPackage(output)).IsNull();

    [Test]
    public async Task HomePackagesLeaveOutTheFallbackOfTheSettings()
        => await Assert.That(AndroidOutputParser.ParseHomePackages(GoogleTvHomeScreens)).IsEquivalentTo(
        [
            "com.google.android.apps.tv.launcherx",
            "com.google.android.tungsten.setupwraith",
            "com.spocky.projengmenu"
        ]);

    [Test]
    public async Task HomePackagesOfFireTv()
        => await Assert.That(AndroidOutputParser.ParseHomePackages(FireTvHomeScreens)).IsEquivalentTo(
            ["com.amazon.tv.launcher", "com.amazon.firehomestarter"]);

    [Test]
    public async Task HomePackagesAfterAFallbackAreKept()
    {
        const string output = """
            priority=-1000 preferredOrder=0
            com.android.tv.settings/.system.FallbackHome
            priority=0 preferredOrder=0
            com.spocky.projengmenu/.ui.home.MainActivity
            """;
        await Assert.That(AndroidOutputParser.ParseHomePackages(output)).IsEquivalentTo(["com.spocky.projengmenu"]);
    }

    [Test]
    public async Task NoHomePackagesInAnEmptyAnswer()
        => await Assert.That(AndroidOutputParser.ParseHomePackages("")).IsEmpty();

    [Test]
    public async Task AppsWithoutAnEntryInALauncherAreLeftOut()
    {
        var (apps, startable) = AndroidOutputParser.ParsePackages(Packages);
        await Assert.That(apps).IsEquivalentTo(["de.swr.avp.ard.tv", "com.google.android.youtube.tv"]);
        await Assert.That(startable).IsEquivalentTo(
            ["com.android.vending", "com.google.android.youtube.tv", "com.android.tv.settings", "de.swr.avp.ard.tv"]);
    }

    [Test]
    public async Task AllAppsAreKeptIfTheLaunchersCouldNotBeRead()
    {
        const string output = "package:com.apple.atve.androidtv.appletv\npackage:com.spotify.tv.android\n\nError: something else\npackage:\nNo activities found\n";
        var (apps, startable) = AndroidOutputParser.ParsePackages(output);
        await Assert.That(apps).IsEquivalentTo(["com.apple.atve.androidtv.appletv", "com.spotify.tv.android"]);
        await Assert.That(startable).IsEmpty();
    }

    [Test]
    public async Task AppLabelsFallBackToThePackageName()
    {
        const string output = "com.google.android.youtube.tv\tYouTube\ncom.example.unnamed\t\nno tab\nnot a package\tName\n";
        var labels = AndroidOutputParser.ParseAppLabels(output);
        await Assert.That(labels).Count().IsEqualTo(2);
        await Assert.That(labels["com.google.android.youtube.tv"]).IsEqualTo("YouTube");
        await Assert.That(labels["com.example.unnamed"]).IsEqualTo("com.example.unnamed");
    }
}
