using UnfoldedCircle.AdbTv.WebSocket;

namespace UnfoldedCircle.AdbTv.Tests;

public class EntityAppStateTests
{
    private static readonly List<string> Apps = ["TiviMate", "YouTube"];

    [Test]
    [Arguments(null)]
    [Arguments("YouTube")]
    [Arguments("Home Screen")]
    [Arguments("Off")]
    public async Task OptionsAreTheAppsHomeScreenAndOff(string? activeApp)
        => await Assert.That(EntityAppState.GetSelectOptions(Apps, activeApp).SequenceEqual(["TiviMate", "YouTube", "Home Screen", "Off"])).IsTrue();

    [Test]
    public async Task SystemAppInFrontIsAnOption()
        => await Assert.That(EntityAppState.GetSelectOptions(Apps, "Settings").SequenceEqual(["TiviMate", "YouTube", "Settings", "Home Screen", "Off"])).IsTrue();

    [Test]
    public async Task OptionsOnlyChangeWithTheListOrASystemApp()
    {
        var state = new EntityAppState { ActiveApp = "YouTube" };
        await Assert.That(state.UpdateOptions(Apps)).IsTrue();
        await Assert.That(state.UpdateOptions(Apps)).IsFalse();

        state.ActiveApp = "TiviMate";
        await Assert.That(state.UpdateOptions(Apps)).IsFalse();

        state.ActiveApp = "Settings";
        await Assert.That(state.UpdateOptions(Apps)).IsTrue();
        await Assert.That(state.Options!).Contains("Settings");

        state.ActiveApp = "YouTube";
        await Assert.That(state.UpdateOptions(Apps)).IsTrue();
        await Assert.That(state.Options!).DoesNotContain("Settings");

        // Just uninstalled, but still the current option: it stays until the next app is in front.
        List<string> remainingApps = ["TiviMate"];
        await Assert.That(state.UpdateOptions(remainingApps)).IsFalse();
        state.ActiveApp = EntityAppState.HomeScreenName;
        await Assert.That(state.UpdateOptions(remainingApps)).IsTrue();
        await Assert.That(state.Options!).DoesNotContain("YouTube");
    }

    [Test]
    public async Task CurrentOptionIsUnknownUntilThereAreOptions()
    {
        var state = new EntityAppState { ActiveApp = EntityAppState.DeviceOffName };
        await Assert.That(state.CurrentOption).IsNull();

        state.UpdateOptions(Apps);
        await Assert.That(state.CurrentOption).IsEqualTo(EntityAppState.DeviceOffName);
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
