using UnfoldedCircle.AdbTv.WebSocket;

namespace UnfoldedCircle.AdbTv.Tests;

public class EntityAppStateTests
{
    private static readonly List<string> Apps = ["TiviMate", "YouTube"];

    [Test]
    [Arguments("YouTube", true)]
    [Arguments("Home Screen", true)]
    [Arguments("--", false)]
    [Arguments("Inputs", false)]
    public async Task OptionsAreTheAppsAndHomeScreen(string activeApp, bool canStart)
    {
        var state = new EntityAppState();
        state.SetActiveApp(activeApp, canStart);
        state.UpdateOptions(Apps);
        await Assert.That(state.Options!.SequenceEqual(["TiviMate", "YouTube", "Home Screen"])).IsTrue();
        await Assert.That(state.ActiveApp).IsEqualTo(activeApp);
    }

    [Test]
    public async Task SystemAppInFrontIsAnOptionIfItCanStart()
    {
        var state = new EntityAppState();
        state.SetActiveApp("Settings", canStart: true);
        state.UpdateOptions(Apps);
        await Assert.That(state.Options!.SequenceEqual(["TiviMate", "YouTube", "Settings", "Home Screen"])).IsTrue();
    }

    [Test]
    public async Task OptionsOnlyChangeWithTheListOrASystemApp()
    {
        var state = new EntityAppState();
        state.SetActiveApp("YouTube", canStart: true);
        await Assert.That(state.UpdateOptions(Apps)).IsTrue();
        await Assert.That(state.UpdateOptions(Apps)).IsFalse();

        state.SetActiveApp("TiviMate", canStart: true);
        await Assert.That(state.UpdateOptions(Apps)).IsFalse();
        state.SetActiveApp(EntityAppState.NoAppName, canStart: false);
        await Assert.That(state.UpdateOptions(Apps)).IsFalse();

        state.SetActiveApp("Settings", canStart: true);
        await Assert.That(state.UpdateOptions(Apps)).IsTrue();
        await Assert.That(state.Options!).Contains("Settings");

        state.SetActiveApp("YouTube", canStart: true);
        await Assert.That(state.UpdateOptions(Apps)).IsTrue();
        await Assert.That(state.Options!).DoesNotContain("Settings");

        // Just uninstalled, but still the current option: it stays until the next app is in front.
        List<string> remainingApps = ["TiviMate"];
        await Assert.That(state.UpdateOptions(remainingApps)).IsFalse();
        state.SetActiveApp(EntityAppState.HomeScreenName, canStart: true);
        await Assert.That(state.UpdateOptions(remainingApps)).IsTrue();
        await Assert.That(state.Options!).DoesNotContain("YouTube");
    }

    [Test]
    public async Task OnlySystemAppsThatCanStartAreFound()
    {
        var state = new EntityAppState();
        state.SystemAppNames["com.android.tv.settings"] = "Settings";
        state.SystemAppNames["com.example.inputs"] = "Inputs";
        await Assert.That(state.FindSystemApp("Settings")).IsNull();

        state.SetStartablePackages(["com.android.tv.settings"]);

        await Assert.That(state.FindSystemApp("settings")).IsEqualTo(("com.android.tv.settings", "Settings"));
        await Assert.That(state.FindSystemApp("Inputs")).IsNull();
        await Assert.That(state.FindSystemApp("YouTube")).IsNull();
    }

    [Test]
    public async Task EmptyAnswerKeepsStartablePackages()
    {
        var state = new EntityAppState();
        await Assert.That(state.StartablePackages).IsNull();
        state.SetStartablePackages([]);
        await Assert.That(state.StartablePackages).IsNotNull();

        state.SetStartablePackages(["com.android.tv.settings"]);
        state.SetStartablePackages([]);
        await Assert.That(state.CanStart("com.android.tv.settings")).IsTrue();
    }

    [Test]
    public async Task ForgetUncertainKeepsKnownNames()
    {
        var state = new EntityAppState { HomePackages = ["com.example.launcher"] };
        state.SystemAppNames["com.android.tv.settings"] = "Settings";
        state.SystemAppNames["com.example.unnamed"] = "com.example.unnamed";

        state.ForgetUncertain();

        await Assert.That(state.HomePackages).IsNull();
        await Assert.That(state.SystemAppNames.Keys).IsEquivalentTo(["com.android.tv.settings"]);
    }
}
