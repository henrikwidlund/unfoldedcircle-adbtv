using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;

using Microsoft.Extensions.Options;

using Theodicean.SharpAdb;
using Theodicean.SharpAdb.Pairing;
using Theodicean.SharpAdb.Services;

using UnfoldedCircle.AdbTv.AdbTv;
using UnfoldedCircle.AdbTv.Configuration;
using UnfoldedCircle.AdbTv.Discovery;
using UnfoldedCircle.AdbTv.Json;
using UnfoldedCircle.AdbTv.Logging;
using UnfoldedCircle.AdbTv.Response;
using UnfoldedCircle.AdbTv.WoL;
using UnfoldedCircle.Models.Events;
using UnfoldedCircle.Models.Shared;
using UnfoldedCircle.Models.Sync;
using UnfoldedCircle.Server.Configuration;
using UnfoldedCircle.Server.DependencyInjection;
using UnfoldedCircle.Server.Extensions;
using UnfoldedCircle.Server.Response;
using UnfoldedCircle.Server.WebSocket;

namespace UnfoldedCircle.AdbTv.WebSocket;

internal sealed partial class AdbWebSocketHandler(
    IConfigurationService<AdbGlobalConfiguration, AdbConfigurationItem> configurationService,
    AdbTvClientFactory adbTvClientFactory,
    AdbMdnsDiscovery adbMdnsDiscovery,
    IOptions<UnfoldedCircleOptions> options,
    ILogger<AdbWebSocketHandler> logger,
    ILoggerFactory loggerFactory) : UnfoldedCircleWebSocketHandler<AdbMediaPlayerCommandId, AdbGlobalConfiguration, AdbConfigurationItem>(configurationService, options, logger)
{
    private readonly AdbTvClientFactory _adbTvClientFactory = adbTvClientFactory;
    private readonly AdbMdnsDiscovery _adbMdnsDiscovery = adbMdnsDiscovery;

    // Real pairing (TCP connect + TLS 1.3 handshake + two SPAKE2 round trips) completes in a
    // couple of seconds on a healthy LAN; this is a generous ceiling for a slow/lossy connection,
    // chosen to fail well before the remote's own client-side setup timeout gives up on us.
    private static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, List<string>> _entityIdAppsMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Dictionary<string, AppReference>> _entityIdAppAliasesMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _entityIdActiveAppMap = new(StringComparer.OrdinalIgnoreCase);
    private volatile ushort _pollingIntervalSeconds = AdbTvServerConstants.DefaultPollingIntervalSeconds;
    private volatile bool _isInStandby;
    private long _exitStandbyTimestamp;
    private static readonly TimeSpan WakeUpConnectWindow = TimeSpan.FromSeconds(3);

    private sealed record AppReference(string Label, string PackageName, string DisplayName);

    protected override async ValueTask<EntityCommandResult> OnRemoteCommandAsync(
        System.Net.WebSockets.WebSocket socket,
        RemoteEntityCommandMsgData payload,
        string command,
        string wsId,
        CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
    {
        var baseIdentifier = payload.MsgData.EntityId.AsMemory().GetBaseIdentifier();
        var manufacturer = (await GetEntitiesAsync(wsId, commandCancellationToken))
            ?.FirstOrDefault(x => x.EntityId.Equals(baseIdentifier.Span, StringComparison.OrdinalIgnoreCase))?.Manufacturer ?? Manufacturer.Android;
        (string commandToSend, CommandType commandType) = GetMappedCommand(command, manufacturer);
        var adbTvClientHolder = await TryGetAdbTvClientHolderAsync(wsId, payload.MsgData.EntityId, false, commandCancellationToken);
        if (adbTvClientHolder is null)
        {
            _logger.CouldNotFindAdbClient(wsId, baseIdentifier);
            return EntityCommandResult.Failure;
        }

        // App commands accept a raw package, a dynamically discovered application label,
        // or the legacy "Label (package)" form. Unknown remote commands are also offered to
        // the app resolver so a bare label can be used without an APP: prefix.
        if (commandType is CommandType.App or CommandType.Unknown)
        {
            var appIdentifier = commandType == CommandType.App ? commandToSend : command;
            var resolvedApp = await ResolveAppIdentifierAsync(wsId, payload.MsgData.EntityId, appIdentifier, commandCancellationToken);
            if (resolvedApp is not null)
            {
                commandToSend = resolvedApp.PackageName;
                commandType = CommandType.App;
            }
            else if (commandType == CommandType.App)
            {
                return EntityCommandResult.Failure;
            }
        }

        bool isPowerOn = command.Equals(RemoteButtonConstants.On, StringComparison.OrdinalIgnoreCase);
        bool isPowerOff = command.Equals(RemoteButtonConstants.Off, StringComparison.OrdinalIgnoreCase);
        bool isToggle = command.Equals(RemoteButtonConstants.Toggle, StringComparison.OrdinalIgnoreCase);

        var result = await ExecuteCommandAsync(adbTvClientHolder, commandToSend, commandType, isPowerOn, isPowerOff, isToggle, commandCancellationToken);
        if (result == EntityCommandResult.PowerOn)
            _ = PopulateAppsAfterPowerOnAsync(wsId, payload.MsgData.EntityId, cancellationTokenWrapper.RequestAborted);

        return result;
    }

    protected override ValueTask<EntityCommandResult> OnClimateHvacModeCommandAsync(System.Net.WebSockets.WebSocket socket,
        ClimateEntityCommandMsgData payload,
        HvacMode hvacMode,
        string wsId,
        CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
        => ValueTask.FromResult(EntityCommandResult.Other);

    protected override ValueTask<EntityCommandResult> OnClimatePowerCommandAsync(System.Net.WebSockets.WebSocket socket,
        ClimateEntityCommandMsgData payload,
        bool powerOn,
        string wsId,
        CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
        => ValueTask.FromResult(EntityCommandResult.Other);

    protected override ValueTask<EntityCommandResult> OnClimateTargetTemperatureCommandAsync(System.Net.WebSockets.WebSocket socket,
        ClimateEntityCommandMsgData payload,
        float targetTemperature,
        string wsId,
        CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
        => ValueTask.FromResult(EntityCommandResult.Other);

    private static readonly SelectFailed SelectFailedResult = new();

    /// <summary>State of a device that is being polled. Commands and background work must not create it, see <see cref="UpdateEntityGroupAsync"/>.</summary>
    private EntityAppState? TryGetAppState(ReadOnlySpan<char> baseEntityId)
        => _entityAppStates.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(baseEntityId, out var state) ? state : null;

    private void RememberSelectedApp(string entityId, string displayName)
    {
        if (TryGetAppState(entityId.AsSpan().GetBaseIdentifier()) is not { } state)
            return;

        state.HoldActiveApp();
        state.SetActiveApp(displayName, canStart: true);
    }

    protected override async ValueTask<SelectCommandResult> OnSelectOptionCommandAsync(System.Net.WebSockets.WebSocket socket,
        SelectEntityCommandMsgData payload,
        string option,
        string wsId,
        CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
    {
        if (option.Equals(EntityAppState.HomeScreenName, StringComparison.OrdinalIgnoreCase))
            return await SelectHomeScreenAsync(wsId, payload.MsgData.EntityId, commandCancellationToken);

        var app = FindSystemApp(payload.MsgData.EntityId, option)
            ?? await ResolveAppIdentifierAsync(wsId, payload.MsgData.EntityId, option, commandCancellationToken);
        if (app is not null && await StartApp(wsId, payload.MsgData.EntityId, app.PackageName, cancellationTokenWrapper.RequestAborted))
        {
            var alternateLookup = _entityIdActiveAppMap.GetAlternateLookup<ReadOnlySpan<char>>();
            alternateLookup[payload.MsgData.EntityId.AsSpan().GetBaseIdentifier()] = app.DisplayName;
            RememberSelectedApp(payload.MsgData.EntityId, app.DisplayName);
            return new SelectSucceeded(app.DisplayName);
        }

        return SelectFailedResult;
    }

    private async ValueTask<SelectCommandResult> SelectHomeScreenAsync(string wsId, string entityId, CancellationToken cancellationToken)
    {
        var holder = await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken);
        if (holder is null)
            return SelectFailedResult;

        // While the device wakes up, a poll would report the app that was in front before.
        var state = TryGetAppState(entityId.AsSpan().GetBaseIdentifier());
        state?.HoldActiveApp();
        if (!await GoToHomeScreenAsync(holder, wsId, entityId, cancellationToken))
        {
            state?.ReleaseActiveApp();
            return SelectFailedResult;
        }

        _entityIdActiveAppMap.GetAlternateLookup<ReadOnlySpan<char>>()[entityId.AsSpan().GetBaseIdentifier()] = EntityAppState.HomeScreenName;
        RememberSelectedApp(entityId, EntityAppState.HomeScreenName);
        return new SelectSucceeded(EntityAppState.HomeScreenName);
    }

    private async ValueTask<bool> GoToHomeScreenAsync(AdbTvClientHolder holder, string wsId, string entityId, CancellationToken cancellationToken)
    {
        // The home key does not wake up every device: a sleeping Google TV Streamer ignores it. The wake-up key does, but it
        // is acknowledged before the device is awake, so wait until it can handle the home key.
        if (await GetPowerState(holder, cancellationToken) != PowerState.On)
        {
            await ExecuteCommandAsync(holder, AdbTvConstants.Wakeup, CommandType.KeyEvent, isPowerOn: true, isPowerOff: false, isToggle: false, cancellationToken);
            if (await WaitUntilOnAsync(wsId, entityId, cancellationToken) is not { } awakeHolder)
                return false;

            holder = awakeHolder;
        }

        return await TrySendKeyEventAsync(holder, AdbTvConstants.Home, cancellationToken);
    }

    /// <summary>SendKeyEventAsync does not return the result of the command, so this sends the same command and checks it.</summary>
    private async ValueTask<bool> TrySendKeyEventAsync(AdbTvClientHolder holder, string keyCode, CancellationToken cancellationToken)
    {
        var result = await holder.Connection.ExecuteAsync($"input keyevent {keyCode}", cancellationToken);
        if (!result.IsSuccess)
            _logger.KeyEventFailed(holder.ClientKey, keyCode, result.Stderr);

        return result.IsSuccess;
    }

    /// <summary>
    /// A system app is only an option while it is in front, see <see cref="EntityAppState.UpdateOptions"/>. Names are
    /// compared without case, like the names of the listed apps in <see cref="ResolveAppIdentifierAsync"/>.
    /// </summary>
    private AppReference? FindSystemApp(string entityId, string option)
    {
        var baseEntityId = entityId.AsSpan().GetBaseIdentifier();
        if (_entityIdAppsMap.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(baseEntityId, out var apps)
            && apps.Contains(option, StringComparer.OrdinalIgnoreCase))
            return null;

        if (TryGetAppState(baseEntityId) is not { } state)
            return null;

        foreach (var (packageName, name) in state.SystemAppNames)
        {
            if (name.Equals(option, StringComparison.OrdinalIgnoreCase))
                return new AppReference(name, packageName, name);
        }

        return null;
    }

    private async ValueTask<bool> StartApp(string wsId, string entityId, string packageName, CancellationToken cancellationToken)
    {
        var adbTvClientHolder = await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken);
        if (adbTvClientHolder is null)
            return false;

        var result = await adbTvClientHolder.Connection.StartAppAsync(packageName, cancellationToken);
        if (result.IsLaunched)
            return true;

        _logger.FailedToStartApp(wsId, entityId, packageName);
        return false;
    }

    private async ValueTask<AppReference?> ResolveAppIdentifierAsync(
        string wsId,
        string entityId,
        string appIdentifier,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appIdentifier))
            return null;

        var value = appIdentifier.AsMemory().Trim();
        var baseIdentifier = entityId.AsMemory().GetBaseIdentifier();
        var aliasesLookup = _entityIdAppAliasesMap.GetAlternateLookup<ReadOnlySpan<char>>();

        if (aliasesLookup.TryGetValue(baseIdentifier.Span, out var aliases))
        {
            var aliasesAlt = aliases.GetAlternateLookup<ReadOnlySpan<char>>();
            if (aliasesAlt.TryGetValue(value.Span, out var knownApp))
                return knownApp;

            // The canonical UI format is "Application name (package.name)". Accept it even if
            // the app cache has not been populated yet.
            var packageFromDisplayName = TryExtractPackageName(value.Span, out var separatorIndex);
            if (!packageFromDisplayName.IsEmpty)
            {
                if (aliasesAlt.TryGetValue(packageFromDisplayName, out knownApp))
                    return knownApp;

                var label = value.Span[..separatorIndex].Trim();
                return new AppReference(label.ToString(), packageFromDisplayName.ToString(), value.ToString());
            }

            // Preserve backwards compatibility with callers that send a raw package identifier.
            if (AndroidOutputParser.LooksLikePackageName(value.Span))
            {
                if (aliasesAlt.TryGetValue(value.Span, out knownApp))
                    return knownApp;

                return new AppReference(value.ToString(), value.ToString(), value.ToString());
            }
        }
        else
        {
            var packageFromDisplayName = TryExtractPackageName(value.Span, out var separatorIndex);
            if (!packageFromDisplayName.IsEmpty)
            {
                var label = value.Span[..separatorIndex].Trim();
                return new AppReference(label.ToString(), packageFromDisplayName.ToString(), value.ToString());
            }

            if (AndroidOutputParser.LooksLikePackageName(value.Span))
                return new AppReference(value.ToString(), value.ToString(), value.ToString());
        }

        // A bare application name needs the dynamically discovered label cache. Bare labels are
        // registered only when unique; raw packages remain available for unambiguous commands.
        if (!await PopulateApps(wsId, entityId, cancellationToken))
            return null;

        // Labels resolve in the background after PopulateApps returns (see ResolveAppLabelsAsync).
        // Wait for that pass so a bare label sent right after power-on doesn't fail spuriously.
        if (_appLabelResolutionTasks.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(baseIdentifier.Span, out var labelResolutionTask))
            await labelResolutionTask.WaitAsync(cancellationToken);

        if (aliasesLookup.TryGetValue(baseIdentifier.Span, out aliases)
            && aliases.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(value.Span, out var resolvedApp))
            return resolvedApp;

        return null;
    }

    private static ReadOnlySpan<char> TryExtractPackageName(ReadOnlySpan<char> value, out int labelEndIndex)
    {
        labelEndIndex = -1;
        if (!value.EndsWith(')'))
            return null;

        var separatorIndex = value.LastIndexOf(" (", StringComparison.Ordinal);
        if (separatorIndex <= 0)
            return null;

        var packageName = value[(separatorIndex + 2)..^1].Trim();
        if (!AndroidOutputParser.LooksLikePackageName(packageName))
            return null;

        labelEndIndex = separatorIndex;
        return packageName;
    }

    protected override async ValueTask<SelectCommandResult> OnSelectFirstLastCommandAsync(System.Net.WebSockets.WebSocket socket,
        SelectEntityCommandMsgData payload,
        bool first,
        string wsId,
        CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
    {
        if (!await PopulateApps(wsId, payload.MsgData.EntityId, commandCancellationToken))
            return SelectFailedResult;

        var alternateLookup = _entityIdAppsMap.GetAlternateLookup<ReadOnlySpan<char>>();
        var baseIdentifier = payload.MsgData.EntityId.AsMemory().GetBaseIdentifier();
        var apps = alternateLookup[baseIdentifier.Span];
        if (apps.Count == 0)
        {
            _logger.SelectFirstLastNoAppsFound(wsId, payload.MsgData.EntityId);
            return SelectFailedResult;
        }

        var app = first
            ? apps[0]
            : apps[^1];

        var resolvedApp = await ResolveAppIdentifierAsync(wsId, payload.MsgData.EntityId, app, commandCancellationToken);
        if (resolvedApp is not null && await StartApp(wsId, payload.MsgData.EntityId, resolvedApp.PackageName, commandCancellationToken))
        {
            var activeEntityAppAlternativeLookup = _entityIdActiveAppMap.GetAlternateLookup<ReadOnlySpan<char>>();
            activeEntityAppAlternativeLookup[baseIdentifier.Span] = resolvedApp.DisplayName;
            RememberSelectedApp(payload.MsgData.EntityId, resolvedApp.DisplayName);
            return new SelectSucceeded(resolvedApp.DisplayName);
        }

        return SelectFailedResult;
    }

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _appFetchSemaphores = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _appLabelResolutionTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _appFetchLock = new();

    // Installed apps change rarely, and listing the packages is one cheap command. Names are only resolved on a change.
    // Counted in polls, so the load on the device follows the polling interval. At the default interval of five seconds a
    // new app shows up within half a minute, and names that could not be read are tried again every five minutes.
    private const int AppRefreshPolls = 6;
    private const int AppLabelRetryPolls = 60;

    private readonly ConcurrentDictionary<string, EntityAppState> _entityAppStates = new(StringComparer.OrdinalIgnoreCase);

    private bool IsResolvingAppLabels(string baseEntityId)
        => _appLabelResolutionTasks.TryGetValue(baseEntityId, out var task) && !task.IsCompleted;

    /// <summary>
    /// Compares the packages on the device with the cached list, so apps that were installed or removed after the
    /// first fetch show up without restarting the driver. On a change the names are resolved in the background, like after
    /// the first fetch, so the poll does not wait for them. The cached list stays in place until then. Returns
    /// <see langword="true"/> if that has been started. Only called from the polling loop.
    /// </summary>
    private async ValueTask<bool> RefreshAppsIfChangedAsync(
        AdbTvClientHolder holder,
        string wsId,
        string baseEntityId,
        EntityAppState state,
        CancellationToken cancellationToken)
    {
        if (!_entityIdAppAliasesMap.TryGetValue(baseEntityId, out var aliases) || IsResolvingAppLabels(baseEntityId))
            return false;

        state.PollsSinceLabelAttempt++;
        if (++state.PollsSinceRefresh < AppRefreshPolls)
            return false;

        state.PollsSinceRefresh = 0;
        // Every device has a home screen, so an empty answer was an error. Ask again.
        if (state.HomePackages is { Count: 0 })
            state.HomePackages = null;

        var retryLabels = state.PollsSinceLabelAttempt >= AppLabelRetryPolls;
        if (retryLabels)
        {
            state.PollsSinceLabelAttempt = 0;
            state.ForgetUncertain();
        }

        var packageNames = await GetAppPackagesAsync(holder, baseEntityId, cancellationToken);
        // The package manager answers with nothing while it is still starting. That is far more likely than a device
        // without any app, so the known list stays.
        if (packageNames.Count == 0)
            return false;

        var known = aliases.Values.DistinctBy(static app => app.PackageName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static app => app.PackageName, StringComparer.OrdinalIgnoreCase);
        var changed = known.Count != packageNames.Count || !packageNames.TrueForAll(known.ContainsKey);
        var unnamed = known.Values.Any(static app => app.DisplayName.Equals(app.PackageName, StringComparison.OrdinalIgnoreCase));
        if (!changed && !(unnamed && retryLabels))
            return false;

        if (changed)
        {
            // A new app can be a home screen, too.
            state.HomePackages = null;
            _logger.AppListChanged(baseEntityId, known.Count, packageNames.Count);
        }

        state.PollsSinceLabelAttempt = 0;
        _appLabelResolutionTasks[baseEntityId] = ResolveAppLabelsAsync(wsId, baseEntityId, packageNames, cancellationToken);
        return true;
    }

    /// <summary>
    /// Name of the app in front, however it was started. Returns <see langword="null"/> if it is not known right now,
    /// for example while the screen saver runs: the last known name stays then.
    /// </summary>
    private async ValueTask<(string Name, bool CanStart)?> GetActiveAppAsync(
        AdbTvClientHolder holder,
        string baseEntityId,
        EntityAppState state,
        string? packageName,
        CancellationToken cancellationToken)
    {
        // Until the names are resolved the list can hold package names, which are no use on the display.
        if (state.HoldsActiveApp || IsResolvingAppLabels(baseEntityId))
            return null;

        if (packageName is null)
            return null;

        if (state.HomePackages is not { } homePackages)
        {
            var homeScreens = await holder.Connection.ExecuteAsync(AndroidOutputParser.HomeScreensCommand, cancellationToken);
            state.HomePackages = homePackages = AndroidOutputParser.ParseHomePackages(homeScreens.Stdout);
        }

        if (homePackages.Contains(packageName))
            return (EntityAppState.HomeScreenName, true);

        if (_entityIdAppAliasesMap.TryGetValue(baseEntityId, out var aliases) && aliases.TryGetValue(packageName, out var app))
            return (app.DisplayName, true);

        // Settings, the store and other system apps are not part of the list, but they can be in front.
        var canStart = _startablePackages.TryGetValue(baseEntityId, out var startable) && startable.Contains(packageName);
        if (state.SystemAppNames.TryGetValue(packageName, out var systemAppName))
            return (systemAppName, canStart);

        // A failed lookup is remembered as well, otherwise the helper would run on every poll.
        var labels = await GetAppLabelsAsync(holder, [packageName], cancellationToken);
        return (state.SystemAppNames[packageName] = labels?.GetValueOrDefault(packageName) ?? packageName, canStart);
    }

    private static async Task<string?> GetForegroundPackageAsync(AdbTvClientHolder holder, CancellationToken cancellationToken)
        => AndroidOutputParser.ParseForegroundPackage(
            (await holder.Connection.ExecuteAsync(AndroidOutputParser.ForegroundActivityCommand, cancellationToken)).Stdout);

    /// <summary>All packages with an entry in a launcher, by device. Tells if a system app in front can be started.</summary>
    private readonly ConcurrentDictionary<string, HashSet<string>> _startablePackages = new(StringComparer.OrdinalIgnoreCase);

    private async Task<List<string>> GetAppPackagesAsync(AdbTvClientHolder holder, string baseEntityId, CancellationToken cancellationToken)
    {
        var result = await holder.Connection.ExecuteAsync(AndroidOutputParser.PackagesCommand, cancellationToken);
        var (apps, startable) = AndroidOutputParser.ParsePackages(result.Stdout);
        if (startable.Count > 0)
            _startablePackages[baseEntityId] = startable;

        return apps;
    }

    private async ValueTask<bool> PopulateApps(string wsId, string entityId, CancellationToken cancellationToken)
    {
        var baseIdentifier = entityId.AsMemory().GetBaseIdentifier();
        var alternateLookup = _entityIdAppsMap.GetAlternateLookup<ReadOnlySpan<char>>();
        if (alternateLookup.ContainsKey(baseIdentifier.Span))
            return true;

        SemaphoreSlim? semaphore;
        lock (_appFetchLock)
        {
            var alternateAppFetchSemaphores = _appFetchSemaphores.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!alternateAppFetchSemaphores.TryGetValue(baseIdentifier.Span, out semaphore) || semaphore == null)
            {
                semaphore = new SemaphoreSlim(1, 1);
                alternateAppFetchSemaphores[baseIdentifier.Span] = semaphore;
            }
        }

        if (await semaphore.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken))
        {
            try
            {
                if (alternateLookup.ContainsKey(baseIdentifier.Span))
                    return true;

                var adbClientHolder = await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken);
                if (adbClientHolder is null)
                {
                    _logger.PopulateAppsYieldedNoApps(wsId, entityId);
                    return false;
                }

                // Publish package identifiers first so the source/options list is available as soon as
                // pm returns. Friendly labels are resolved in the background and replace this list later.
                var baseEntityId = baseIdentifier.ToString();
                var packageNames = await GetAppPackagesAsync(adbClientHolder, baseEntityId, cancellationToken);
                SetAppsCache(baseEntityId,
                    packageNames.Select(static packageName => new AppReference(packageName, packageName, packageName)).ToList());

                if (packageNames.Count > 0)
                {
                    _ = _appLabelResolutionTasks.GetOrAdd(baseEntityId,
                        _ => ResolveAppLabelsAsync(wsId, entityId, packageNames, cancellationToken));
                }

                return true;
            }
            finally
            {
                semaphore.Release();
            }
        }

        _logger.FailedToAcquireSemaphoreForPopulateApps(wsId, entityId);
        return false;
    }

    private async Task ResolveAppLabelsAsync(
        string wsId,
        string entityId,
        List<string> packageNames,
        CancellationToken cancellationToken)
    {
        try
        {
            var adbClientHolder = await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken);
            if (adbClientHolder is null)
                return;

            var labelsByPackage = await GetAppLabelsAsync(adbClientHolder, packageNames, cancellationToken);
            var baseEntityId = entityId.AsMemory().GetBaseIdentifier().ToString();
            _entityIdAppAliasesMap.TryGetValue(baseEntityId, out var knownApps);
            var appReferences = packageNames.ConvertAll(packageName =>
            {
                if (labelsByPackage is not null && labelsByPackage.TryGetValue(packageName, out var label))
                    return new AppReference(label, packageName, label);

                // Without an answer, apps keep the name they had. New ones are listed with the package name.
                return knownApps?.GetValueOrDefault(packageName) ?? new AppReference(packageName, packageName, packageName);
            });

            // Setting the list again would send it to the Remote again.
            if (knownApps is null || !knownApps.Values.ToHashSet().SetEquals(appReferences))
                SetAppsCache(baseEntityId, appReferences);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // expected on disconnect / shutdown
        }
        catch (Exception e)
        {
            _logger.FailedToResolveAndroidApplicationLabels(e, entityId);
        }
    }

    // The helper stays on the device, so checking once per connection is enough. The entry goes away with the connection.
    private static readonly ConditionalWeakTable<AdbConnection, HelperState> HelperStates = new();

    private sealed class HelperState
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public bool IsReady { get; set; }
    }

    /// <summary>
    /// Runs the helper, uploads it before if needed. Returns the output, or <see langword="null"/> if the helper can't be
    /// used. An empty output is a valid answer.
    /// </summary>
    private static async Task<string?> ExecuteHelperAsync(AdbTvClientHolder holder, string arguments, CancellationToken cancellationToken)
    {
        if (!AppNamesHelper.IsAvailable)
            return null;

        var path = AppNamesHelper.RemotePath;
        var state = HelperStates.GetValue(holder.Connection, static _ => new HelperState());
        await state.Semaphore.WaitAsync(cancellationToken);
        try
        {
            if (!state.IsReady)
            {
                state.IsReady = (await holder.Connection.ExecuteAsync($"test -s {path}", cancellationToken)).IsSuccess
                    || (await holder.Connection.ExecuteAsync(
                        $"printf '%s' '{AppNamesHelper.DexBase64}' | base64 -d > {path} && chmod 644 {path}", cancellationToken)).IsSuccess;
            }

            if (!state.IsReady)
                return null;
        }
        finally
        {
            state.Semaphore.Release();
        }

        var result = await holder.Connection.ExecuteAsync($"app_process -cp {path} /system/bin {arguments}", cancellationToken);
        if (result.IsSuccess)
            return result.Stdout;

        // app_process fails if the file is gone, for example after a factory reset. Look again before the next use.
        state.IsReady = false;
        return null;
    }

    /// <summary>Asks the device for the application names. Returns <see langword="null"/> if the helper can't be used.</summary>
    private static async Task<Dictionary<string, string>?> GetAppLabelsAsync(AdbTvClientHolder holder, List<string> packageNames, CancellationToken cancellationToken)
        => await ExecuteHelperAsync(holder, $"uc.adbtv.AppNames {string.Join(' ', packageNames)}", cancellationToken) is { } output
            ? AndroidOutputParser.ParseAppLabels(output)
            : null;

    private void SetAppsCache(string baseEntityId, List<AppReference> appReferences)
    {
        var sortedAppReferences = appReferences
            .OrderBy(static app => app.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var apps = sortedAppReferences.Select(static app => app.DisplayName).ToList();
        var aliases = new Dictionary<string, AppReference>(StringComparer.OrdinalIgnoreCase);
        var labelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var app in sortedAppReferences)
        {
            aliases[app.PackageName] = app;
            labelCounts[app.Label] = labelCounts.TryGetValue(app.Label, out var count) ? count + 1 : 1;
        }

        foreach (var app in sortedAppReferences)
        {
            if (labelCounts[app.Label] != 1)
                continue;

            // Edge case where one app's package name alias matches another one's identifier
            if (aliases.TryGetValue(app.Label, out var existing) && !ReferenceEquals(existing, app))
                continue;

            aliases[app.Label] = app;
        }

        _entityIdAppsMap[baseEntityId] = apps;
        _entityIdAppAliasesMap[baseEntityId] = aliases;
    }

    protected override async ValueTask<SelectCommandResult> OnSelectNextPreviousCommandAsync(System.Net.WebSockets.WebSocket socket,
        SelectEntityCommandMsgData payload,
        bool next,
        bool cycle,
        string wsId,
        CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
    {
        if (!await PopulateApps(wsId, payload.MsgData.EntityId, commandCancellationToken))
            return SelectFailedResult;

        var baseIdentifier = payload.MsgData.EntityId.AsMemory().GetBaseIdentifier();
        var entityIdAppsMapAlternate = _entityIdAppsMap.GetAlternateLookup<ReadOnlySpan<char>>();
        var entityIdActiveAppMapAlternate = _entityIdActiveAppMap.GetAlternateLookup<ReadOnlySpan<char>>();
        var apps = entityIdAppsMapAlternate[baseIdentifier.Span];
        if (apps.Count == 0)
        {
            _logger.SelectNextPreviousNoAppsFound(wsId, payload.MsgData.EntityId);
            return SelectFailedResult;
        }

        int currentIndex = entityIdActiveAppMapAlternate.TryGetValue(baseIdentifier.Span, out var activeApp) ? apps.IndexOf(activeApp) : -1;
        // The home screen and system apps are not in this list, and no app is active while the device is off. "Next" starts with the first app then, "previous" with the last one.
        if (currentIndex < 0 && !next)
            currentIndex = apps.Count;

        int nextIndex = next ? currentIndex + 1 : currentIndex - 1;
        if (cycle)
        {
            if (nextIndex >= apps.Count)
                nextIndex = 0;
            else if (nextIndex < 0)
                nextIndex = apps.Count - 1;
        }
        else
        {
            if (nextIndex >= apps.Count || nextIndex < 0)
            {
                _logger.SelectNextPreviousNoAppsOutOfBounds(wsId, payload.MsgData.EntityId, nextIndex, apps.Count);
                return SelectFailedResult;
            }
        }

        var app = apps[nextIndex];
        var resolvedApp = await ResolveAppIdentifierAsync(wsId, payload.MsgData.EntityId, app, commandCancellationToken);
        if (resolvedApp is not null && await StartApp(wsId, payload.MsgData.EntityId, resolvedApp.PackageName, commandCancellationToken))
        {
            entityIdActiveAppMapAlternate[baseIdentifier.Span] = resolvedApp.DisplayName;
            RememberSelectedApp(payload.MsgData.EntityId, resolvedApp.DisplayName);
            return new SelectSucceeded(resolvedApp.DisplayName);
        }
        return SelectFailedResult;
    }

    protected override async ValueTask<bool> IsEntityReachableAsync(string wsId, string entityId, CancellationToken cancellationToken)
        // Asked before every command. While a position is being chosen, the first one has just checked the device.
        => IsChoosingPosition(entityId) || await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken) is not null;

    protected override async ValueTask<EntityCommandResult> OnMediaPlayerCommandAsync(System.Net.WebSockets.WebSocket socket,
        MediaPlayerEntityCommandMsgData<AdbMediaPlayerCommandId> payload,
        string wsId,
        CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
    {
        // Before getting the client, which talks to the device: many positions arrive while choosing, only the last one counts.
        if (payload.MsgData.CommandId == AdbMediaPlayerCommandId.Seek)
        {
            // Not the token of the command: the seek runs after the command has returned.
            return payload.MsgData.Params?.MediaPosition is { } mediaPosition
                ? await SeekAsync(socket, wsId, payload.MsgData.EntityId, (int)mediaPosition, cancellationTokenWrapper.RequestAborted)
                : EntityCommandResult.Failure;
        }

        var adbTvClientHolder = await TryGetAdbTvClientHolderAsync(wsId, payload.MsgData.EntityId, false, commandCancellationToken);
        if (adbTvClientHolder is null)
            return EntityCommandResult.Failure;

        (string command, CommandType commandType) = GetMappedCommand(payload.MsgData.CommandId, adbTvClientHolder.ClientKey.Manufacturer, payload.MsgData.Params?.Source);
        if (commandType == CommandType.App)
        {
            var resolvedApp = await ResolveAppIdentifierAsync(wsId, payload.MsgData.EntityId, command, commandCancellationToken);
            if (resolvedApp is null)
                return EntityCommandResult.Failure;

            command = resolvedApp.PackageName;
        }

        bool isPowerOn = payload.MsgData.CommandId == AdbMediaPlayerCommandId.On;
        bool isPowerOff = payload.MsgData.CommandId == AdbMediaPlayerCommandId.Off;
        bool isToggle = payload.MsgData.CommandId == AdbMediaPlayerCommandId.Toggle;

        var result = await ExecuteCommandAsync(adbTvClientHolder, command, commandType, isPowerOn, isPowerOff, isToggle, commandCancellationToken);
        if (result == EntityCommandResult.PowerOn)
            _ = PopulateAppsAfterPowerOnAsync(wsId, payload.MsgData.EntityId, cancellationTokenWrapper.RequestAborted);

        return result;
    }

    /// <summary>
    /// Returns <see langword="null"/> if the device is still not on after 20 attempts. Between them are 250 ms, and every
    /// attempt also takes as long as the device needs to connect and to answer.
    /// </summary>
    private async ValueTask<AdbTvClientHolder?> WaitUntilOnAsync(string wsId, string entityId, CancellationToken cancellationToken)
    {
        // WOL/key-event acknowledgement precedes Android becoming fully Awake. Retry briefly
        // so the next command is sent as soon as the device can handle it.
        for (var attempt = 0; attempt < 20 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            var holder = await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken);
            if (holder is not null && await GetPowerState(holder, cancellationToken) == PowerState.On)
                return holder;

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        return null;
    }

    private async Task PopulateAppsAfterPowerOnAsync(string wsId, string entityId, CancellationToken cancellationToken)
    {
        try
        {
            if (await WaitUntilOnAsync(wsId, entityId, cancellationToken) is not null)
                await PopulateApps(wsId, entityId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // expected on disconnect / shutdown
        }
        catch (Exception e)
        {
            _logger.FailedToPopulateAndroidApplicationsAfterPowerOn(e, entityId);
        }
    }

    protected override async ValueTask OnConnectAsync(ConnectEvent payload, string wsId, CancellationToken cancellationToken)
    {
        var adbTvClientKeys = await TryGetAdbTvClientKeysAsync(wsId, cancellationToken);
        if (adbTvClientKeys is { Length: > 0 })
        {
            foreach (var adbTvClientKey in adbTvClientKeys)
                RemoteStates[adbTvClientKey] = RemoteState.Off;
        }
    }

    protected override ValueTask<bool> OnDisconnectAsync(DisconnectEvent payload, string wsId, CancellationToken cancellationToken)
        => TryDisconnectAdbClientsAsync(wsId, cancellationToken);

    protected override ValueTask OnAbortDriverSetupAsync(AbortDriverSetupEvent payload, string wsId, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;

    protected override async ValueTask OnEnterStandbyAsync(EnterStandbyEvent payload, string wsId, CancellationToken cancellationToken)
    {
        _isInStandby = true;
        await AdbTvClientFactory.RemoveAllClients();
    }

    protected override ValueTask OnExitStandbyAsync(ExitStandbyEvent payload, string wsId, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _exitStandbyTimestamp, Stopwatch.GetTimestamp());
        _isInStandby = false;
        return ValueTask.CompletedTask;
    }

    private readonly ConcurrentDictionary<string, PowerState> _reportedPowerStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<string>> _reportedApps = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task HandleEventUpdatesAsync(System.Net.WebSockets.WebSocket socket, string wsId, SubscribedEntitiesHolder subscribedEntitiesHolder, CancellationToken cancellationToken)
    {
        var configuration = await _configurationService.GetConfigurationAsync(cancellationToken);
        _pollingIntervalSeconds = GetPollingIntervalSeconds(configuration.GlobalConfiguration.PollingIntervalSeconds);
        var timerPollingIntervalSeconds = _pollingIntervalSeconds;
        using var periodicTimer = new PeriodicTimer(TimeSpan.FromSeconds(timerPollingIntervalSeconds));
        do
        {
            // Polling would reconnect the clients dropped on standby.
            if (_isInStandby)
                continue;

            // Right after wake-up the network can be missing for a short time.
            // Use the full retry budget, so a failed first attempt does not start the back-off.
            var isBackground = Stopwatch.GetElapsedTime(Interlocked.Read(ref _exitStandbyTimestamp)) > WakeUpConnectWindow;
            await Parallel.ForEachAsync(subscribedEntitiesHolder.SubscribedEntities, cancellationToken,
                async (group, token) =>
                {
                    try
                    {
                        await UpdateEntityGroupAsync(socket, wsId, group.Key, group.Value, false, isBackground, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // expected on shutdown / disconnect
                    }
                    catch (Exception e)
                    {
                        _logger.FailureDuringEvent(e, wsId, group.Key);
                    }
                });
            if (timerPollingIntervalSeconds != _pollingIntervalSeconds)
            {
                timerPollingIntervalSeconds = _pollingIntervalSeconds;
                periodicTimer.Period = TimeSpan.FromSeconds(timerPollingIntervalSeconds);
            }
        } while (!cancellationToken.IsCancellationRequested && await periodicTimer.WaitForNextTickAsync(cancellationToken));
    }

    private static IGrouping<ReadOnlyMemory<char>, string>[] GroupIdentifiers(string[] entityIds)
    {
        return
        [
            .. entityIds
                .GroupBy(static x => x.AsMemory().GetBaseIdentifier(), ReadOnlyMemoryCharComparer.Instance)
        ];
    }


    private async Task UpdateEntityGroupAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string baseEntityId,
        HashSet<SubscribedEntity> subscribedEntities,
        bool forceEmit,
        bool isBackground,
        CancellationToken cancellationToken)
    {
        // The only place that creates the state, and before anything is awaited: work that is still running after an
        // unsubscribe keeps its reference, but does not bring the state back.
        bool needsApps = subscribedEntities.Any(static e => e.EntityType is EntityType.MediaPlayer or EntityType.Select);
        var appState = needsApps ? _entityAppStates.GetOrAdd(baseEntityId, static _ => new EntityAppState()) : null;
        var mediaPlayer = subscribedEntities.FirstOrDefault(static e => e.EntityType is EntityType.MediaPlayer);
        var mediaState = mediaPlayer is null ? null : _entityMediaStates.GetOrAdd(baseEntityId, static _ => new EntityMediaState(TimeProvider.System));

        var holder = await TryGetAdbTvClientHolderAsync(wsId, baseEntityId, isBackground, cancellationToken);
        PowerState power;
        if (holder is null)
        {
            power = PowerState.Unknown;
        }
        else
        {
            try
            {
                power = await GetPowerState(holder, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Connection can fault mid-command - evict and retry once now instead of waiting for next poll tick.
                _logger.PowerStateQueryFailedReconnecting(e, wsId, baseEntityId);
                await _adbTvClientFactory.TryRemoveClientAsync(holder.ClientKey);
                holder = await TryGetAdbTvClientHolderAsync(wsId, baseEntityId, isBackground, cancellationToken);
                power = holder is null
                    ? PowerState.Unknown
                    : await GetPowerState(holder, cancellationToken);
            }
        }

        var powerChanged = forceEmit
            || !_reportedPowerStates.TryGetValue(baseEntityId, out var previousPower)
            || previousPower != power;
        if (powerChanged)
        {
            _reportedPowerStates[baseEntityId] = power;
            if (holder is not null)
                RemoteStates[holder.ClientKey] = MapRemote(power);
        }

        // Fetch apps only when device is awake. Skips pm exec on Off / Dozing / Unknown — avoids any wake risk.
        List<string>? apps = null;
        bool appsChanged = false;
        bool labelResolutionStarted = false;
        (string Name, bool CanStart)? activeApp = null;
        string? foregroundPackage = null;
        bool foregroundIsKnown = false;
        if (appState is not null)
        {
            try
            {
                if (power == PowerState.On && await PopulateApps(wsId, baseEntityId, cancellationToken))
                {
                    if (holder is not null)
                        labelResolutionStarted = await RefreshAppsIfChangedAsync(holder, wsId, baseEntityId, appState, cancellationToken);

                    var lookup = _entityIdAppsMap.GetAlternateLookup<ReadOnlySpan<char>>();
                    if (lookup.TryGetValue(baseEntityId.AsSpan(), out apps)
                        && apps.Count > 0
                        && (forceEmit
                            || !_reportedApps.TryGetValue(baseEntityId, out var reportedApps)
                            || !ReferenceEquals(reportedApps, apps)))
                    {
                        appsChanged = true;
                        _reportedApps[baseEntityId] = apps;
                    }
                }
                else
                {
                    // Polls count while the device sleeps, too. The list is compared right after waking up then.
                    appState.PollsSinceRefresh++;
                }

                if (power == PowerState.On && holder is not null)
                    foregroundPackage = await GetForegroundPackageAsync(holder, cancellationToken);
                foregroundIsKnown = true;

                if (subscribedEntities.Any(static e => e.EntityType is EntityType.Select))
                {
                    activeApp = power switch
                    {
                        PowerState.On when holder is not null => await GetActiveAppAsync(holder, baseEntityId, appState, foregroundPackage, cancellationToken),
                        PowerState.Off => (EntityAppState.NoAppName, false),
                        _ => null
                    };
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // The power state is known at this point and has to go out, whatever happens to the apps.
                _logger.FailedToUpdateApps(e, baseEntityId);
            }
        }

        bool activeAppChanged = false;
        bool optionsChanged = false;
        if (appState is not null && subscribedEntities.Any(static e => e.EntityType is EntityType.Select))
        {
            // Checked again, an option can have been selected while the device was asked.
            if (activeApp is { } current && !appState.HoldsActiveApp)
            {
                activeAppChanged = !current.Name.Equals(appState.ActiveApp, StringComparison.Ordinal);
                appState.SetActiveApp(current.Name, current.CanStart);
                // "Next" and "previous" start from the app that is really in front.
                _entityIdActiveAppMap[baseEntityId] = current.Name;
            }

            // The apps are not fetched while the device sleeps, the last known ones stay. Without any, right after a start
            // of the driver, nothing is sent, so the list on the Remote is not replaced by one without apps.
            if ((apps ?? _reportedApps.GetValueOrDefault(baseEntityId)) is { } knownApps)
                optionsChanged = appState.UpdateOptions(knownApps) || forceEmit;
        }

        foreach (var sub in subscribedEntities)
        {
            switch (sub.EntityType)
            {
                case EntityType.MediaPlayer:
                    await EmitMediaPlayerDeltaAsync(socket, wsId, sub.EntityId, power, mediaState?.Reported, apps, powerChanged, appsChanged, cancellationToken);
                    break;
                case EntityType.Remote when powerChanged:
                    await SendMessageAsync(socket,
                        ResponsePayloadHelpers.CreateRemoteStateChangedResponsePayload(
                            new RemoteStateChangedEventMessageDataAttributes { State = MapRemote(power) },
                            sub.EntityId),
                        wsId, cancellationToken);
                    break;
                case EntityType.Select:
                    await EmitSelectDeltaAsync(socket, wsId, sub.EntityId, power, appState, optionsChanged, activeAppChanged, powerChanged, cancellationToken);
                    break;
            }
        }

        // Last, because it asks the device again. If the query for the app in front failed, the media information stays as it
        // is. If the device is off or can't be reached, there is no app in front, and the media information is cleared.
        if (mediaPlayer is not null && mediaState is not null && foregroundIsKnown)
        {
            try
            {
                await UpdateMediaAsync(socket, wsId, mediaPlayer.EntityId, mediaState, holder, power, foregroundPackage, forceEmit, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.FailedToUpdateMedia(e, baseEntityId);
            }
        }

        // If package identifiers were just emitted or the installed apps changed, push the friendly-name replacement as
        // soon as PackageManager resolution completes. Do not wait for the next polling interval.
        if ((appsChanged || labelResolutionStarted)
            && apps is { Count: > 0 }
            && _appLabelResolutionTasks.TryGetValue(baseEntityId, out var labelResolutionTask))
        {
            _ = EmitResolvedAppsWhenReadyAsync(
                socket,
                wsId,
                baseEntityId,
                [.. subscribedEntities],
                apps,
                labelResolutionTask,
                cancellationToken);
        }
    }

    private async Task EmitResolvedAppsWhenReadyAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string baseEntityId,
        SubscribedEntity[] subscribedEntities,
        List<string> initialApps,
        Task labelResolutionTask,
        CancellationToken cancellationToken)
    {
        try
        {
            await labelResolutionTask.WaitAsync(cancellationToken);

            var lookup = _entityIdAppsMap.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(baseEntityId.AsSpan(), out var resolvedApps)
                || resolvedApps.Count == 0
                || ReferenceEquals(initialApps, resolvedApps))
                return;

            // Unsubscribed in the meantime.
            if (TryGetAppState(baseEntityId) is not { } state)
                return;

            _reportedApps[baseEntityId] = resolvedApps;
            var optionsChanged = state.UpdateOptions(resolvedApps);
            foreach (var sub in subscribedEntities)
            {
                switch (sub.EntityType)
                {
                    case EntityType.MediaPlayer:
                        await EmitMediaPlayerDeltaAsync(socket, wsId, sub.EntityId, PowerState.On, null, resolvedApps, false, true, cancellationToken);
                        break;
                    case EntityType.Select:
                        await EmitSelectDeltaAsync(socket, wsId, sub.EntityId, PowerState.On, state, optionsChanged, false, false, cancellationToken);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // expected on disconnect / shutdown
        }
        catch (Exception e)
        {
            _logger.FailedToEmitResolvedAndroidApplicationLabels(e, baseEntityId);
        }
    }

    private Task EmitMediaPlayerDeltaAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string entityId,
        PowerState power,
        ReportedMedia? media,
        List<string>? apps,
        bool powerChanged,
        bool appsChanged,
        CancellationToken cancellationToken)
    {
        if (!powerChanged && !appsChanged)
            return Task.CompletedTask;

        var attrs = new DeltaMediaPlayerStateChangedEventMessageDataAttributes
        {
            State = powerChanged ? MapMediaPlayer(power, media?.Playback) : null,
            SourceList = appsChanged && apps is { Count: > 0 } ? GetSourceList(apps) : null
        };

        return SendMessageAsync(socket,
            ResponsePayloadHelpers.CreateMediaPlayerStateChangedResponsePayload(attrs, entityId),
            wsId, cancellationToken);
    }

    private Task EmitSelectDeltaAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string entityId,
        PowerState power,
        EntityAppState? appState,
        bool optionsChanged,
        bool activeAppChanged,
        bool powerChanged,
        CancellationToken cancellationToken)
    {
        // Read here and not earlier: the update on subscribe, a poll and the lookup of the names can overlap, and the one that
        // sends last must not send older options.
        var selectOptions = optionsChanged ? appState?.Options : null;
        var currentOption = appState?.ActiveApp;
        if (!powerChanged && selectOptions is null && (!activeAppChanged || currentOption is null))
            return Task.CompletedTask;

        var attrs = new SelectStateChangedEventMessageDataAttributes
        {
            State = powerChanged ? MapSelect(power) : null,
            // The attribute is part of every message, even if it is null, and null clears it on the Remote. So it is always
            // set, not only on a change.
            CurrentOption = currentOption,
            Options = selectOptions
        };

        return SendMessageAsync(socket,
            ResponsePayloadHelpers.CreateSelectStateChangedPayload(attrs, entityId, AdbTvServerConstants.AppListSelectSuffix),
            wsId, cancellationToken);
    }

    private static string[] GetSourceList(List<string> apps) =>
    [
        .. apps,
        AdbTvRemoteCommands.InputHdmi1,
        AdbTvRemoteCommands.InputHdmi2,
        AdbTvRemoteCommands.InputHdmi3,
        AdbTvRemoteCommands.InputHdmi4
    ];

    private static State MapMediaPlayer(PowerState power, State? playback) => power switch
    {
        PowerState.On => playback ?? State.On,
        PowerState.Off => State.Off,
        _ => State.Unknown
    };

    private static RemoteState MapRemote(PowerState power) => power switch
    {
        PowerState.On => RemoteState.On,
        PowerState.Off => RemoteState.Off,
        _ => RemoteState.Unknown
    };

    private static SelectState MapSelect(PowerState power) => power switch
    {
        PowerState.On or PowerState.Off => SelectState.On,
        _ => SelectState.Unknown
    };

    private async ValueTask<EntityCommandResult> ExecuteCommandAsync(
        AdbTvClientHolder adbTvClientHolder,
        string command,
        CommandType commandType,
        bool isPowerOn,
        bool isPowerOff,
        bool isToggle,
        CancellationToken cancellationToken)
    {
        switch (commandType)
        {
            case CommandType.KeyEvent:
                if (isPowerOn)
                    await WakeOnLan.SendWakeOnLanAsync(adbTvClientHolder.ClientKey.MacAddress, IPAddress.Parse(adbTvClientHolder.ClientKey.IpAddress), _logger);

                await adbTvClientHolder.Connection.SendKeyEventAsync(Enum.Parse<KeyCode>(command), cancellationToken);

                var result = isPowerOn ? EntityCommandResult.PowerOn
                    : isPowerOff ? EntityCommandResult.PowerOff
                    : isToggle ? HandleToggleResult(adbTvClientHolder.ClientKey)
                    : EntityCommandResult.Other;

                if (result == EntityCommandResult.PowerOn)
                    RemoteStates[adbTvClientHolder.ClientKey] = RemoteState.On;
                else if (result == EntityCommandResult.PowerOff)
                    RemoteStates[adbTvClientHolder.ClientKey] = RemoteState.Off;

                return result;
            case CommandType.Raw:

                var shellResult = await adbTvClientHolder.Connection.ExecuteAsync(command, cancellationToken);
                if (shellResult.IsSuccess)
                    return EntityCommandResult.Other;

                _logger.RawCommandFailed(adbTvClientHolder.ClientKey, command, shellResult.Stderr);
                return EntityCommandResult.Failure;
            case CommandType.App:
                var adbAppLaunchResult = await adbTvClientHolder.Connection.StartAppAsync(command, cancellationToken);
                if (adbAppLaunchResult.IsLaunched)
                    return EntityCommandResult.Other;

                _logger.AppLaunchFailed(adbTvClientHolder.ClientKey, command, adbAppLaunchResult.FailureReason);
                return EntityCommandResult.Failure;
            case CommandType.NoOp:
                var noOpIsPowerOn = command.Equals(AdbTvRemoteCommands.PowerStateOn, StringComparison.OrdinalIgnoreCase);
                RemoteStates[adbTvClientHolder.ClientKey] = noOpIsPowerOn ? RemoteState.On : RemoteState.Off;
                return noOpIsPowerOn ? EntityCommandResult.PowerOn : EntityCommandResult.PowerOff;
            case CommandType.Unknown:
            default:
                _logger.UnknownCommand(command);
                return EntityCommandResult.Failure;
        }

        static EntityCommandResult HandleToggleResult(in AdbTvClientKey adbTvClientKey)
        {
            if (RemoteStates.TryGetValue(adbTvClientKey, out var remoteState))
            {
                return remoteState switch
                {
                    RemoteState.On => EntityCommandResult.PowerOff,
                    RemoteState.Off or RemoteState.Unknown => EntityCommandResult.PowerOn,
                    _ => EntityCommandResult.Other
                };
            }

            RemoteStates[adbTvClientKey] = RemoteState.On;
            return EntityCommandResult.PowerOn;
        }
    }

    protected override ValueTask<DeviceState> OnGetDeviceStateAsync(GetDeviceStateMsg payload, string wsId, CancellationToken cancellationToken)
        => ValueTask.FromResult(DeviceState.Connected);

    protected override async ValueTask<IReadOnlyCollection<AvailableEntity>> OnGetAvailableEntitiesAsync(GetAvailableEntitiesMsg payload, string wsId, CancellationToken cancellationToken)
        => [.. GetAvailableEntities(await GetEntitiesAsync(wsId, cancellationToken))];

    protected override ValueTask OnSubscribeEventsAsync(System.Net.WebSockets.WebSocket socket, SubscribeEventsMsg payload, string wsId, CancellationTokenWrapper cancellationTokenWrapper,
        CancellationToken commandCancellationToken)
    {
        if (payload.MsgData?.EntityIds is not { Length: > 0 })
            return ValueTask.CompletedTask;

        foreach (var entityId in payload.MsgData.EntityIds)
            cancellationTokenWrapper.AddSubscribedEntity(entityId);

        var groupedEntities = GroupIdentifiers(payload.MsgData.EntityIds);

        // Subscribe response must not block on per-device availability checks. A single offline device can take
        // several seconds to fail. Run initial state emission as fire-and-forget under RequestAborted.
        _ = Parallel.ForEachAsync(groupedEntities,
            new ParallelOptions { CancellationToken = cancellationTokenWrapper.RequestAborted, MaxDegreeOfParallelism = Math.Max(Environment.ProcessorCount, 4) },
            async (entityIdGroup, token) =>
            {
                try
                {
                    var subs = entityIdGroup
                        .Select(static eid => new SubscribedEntity(eid, eid.AsSpan().GetEntityTypeFromIdentifier()))
                        .ToHashSet();
                    await UpdateEntityGroupAsync(socket, wsId, entityIdGroup.Key.ToString(), subs, true, false, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // expected on shutdown
                }
                catch (Exception e)
                {
                    _logger.FailureDuringSubscribeEvents(e, wsId, entityIdGroup.Key.ToString());
                }
            });

        return ValueTask.CompletedTask;
    }

    private static async Task<PowerState> GetPowerState(AdbTvClientHolder adbTvClientHolder, CancellationToken cancellationToken)
    {
        await foreach (string line in adbTvClientHolder.Connection.ExecuteLinesAsync("dumpsys power | grep mWakefulness;", cancellationToken))
        {
            switch (line)
            {
                case var _ when line.Contains("mWakefulness=Asleep", StringComparison.Ordinal):
                case var _ when line.Contains("mWakefulness=Dozing", StringComparison.Ordinal):
                    return PowerState.Off;
                case var _ when line.Contains("mWakefulness=Awake", StringComparison.Ordinal):
                    return PowerState.On;
            }
        }

        return PowerState.Unknown;
    }

    private enum PowerState : byte
    {
        Unknown,
        Off,
        On
    }

    protected override async ValueTask OnUnsubscribeEventsAsync(UnsubscribeEventsMsg payload, string wsId, CancellationTokenWrapper cancellationTokenWrapper)
    {
        var clientKeys = new HashSet<AdbTvClientKey>();
        if (payload.MsgData?.EntityIds is { Length: > 0 })
        {
            foreach (string msgDataEntityId in payload.MsgData.EntityIds)
            {
                cancellationTokenWrapper.RemoveSubscribedEntity(msgDataEntityId);
                var baseId = msgDataEntityId.AsSpan().GetBaseIdentifier();
                _reportedPowerStates.GetAlternateLookup<ReadOnlySpan<char>>().TryRemove(baseId, out _);
                _reportedApps.GetAlternateLookup<ReadOnlySpan<char>>().TryRemove(baseId, out _);
                _entityAppStates.GetAlternateLookup<ReadOnlySpan<char>>().TryRemove(baseId, out _);
                ForgetMedia(baseId);

                if (await TryGetAdbTvClientKeyAsync(wsId, msgDataEntityId, cancellationTokenWrapper.ApplicationStopping) is { } adbClientKey)
                    clientKeys.Add(adbClientKey);
            }
        }
        // If no specific device or entity was specified, dispose all clients for this websocket ID.
        else if (payload.MsgData is { DeviceId: null, EntityIds: null })
        {
            cancellationTokenWrapper.RemoveAllSubscribedEntities();
            _reportedPowerStates.Clear();
            _reportedApps.Clear();
            _entityAppStates.Clear();
            ForgetAllMedia();
        }

        await TryDisconnectAdbClientsAsync(clientKeys, cancellationTokenWrapper.ApplicationStopping);
    }

    protected override async ValueTask<EntityStateChanged[]> OnGetEntityStatesAsync(GetEntityStatesMsg payload, string wsId, CancellationToken cancellationToken)
        => await GetEntitiesAsync(wsId, cancellationToken) is { } entities
            ? [.. GetEntityStates(entities.Select(static x => x.EntityId))]
            : [];

    /// <summary>
    /// Last sent states. Entities without a known state are not included.
    /// </summary>
    private IEnumerable<EntityStateChanged> GetEntityStates(IEnumerable<string> entityIds)
    {
        foreach (var entityId in entityIds)
        {
            if (!_reportedPowerStates.TryGetValue(entityId, out var power))
                continue;

            var apps = _reportedApps.TryGetValue(entityId, out var reportedApps) && reportedApps.Count > 0 ? reportedApps : null;
            _entityAppStates.TryGetValue(entityId, out var appState);
            var media = _entityMediaStates.TryGetValue(entityId, out var mediaState) ? mediaState.Reported : null;

            yield return new RemoteEntityStateChanged
            {
                EntityId = entityId.GetIdentifier(EntityType.Remote),
                EntityType = EntityType.Remote,
                Attributes = new RemoteStateChangedEventMessageDataAttributes { State = MapRemote(power) }
            };

            yield return new SelectEntityStateChanged
            {
                EntityId = entityId.GetIdentifier(EntityType.Select, AdbTvServerConstants.AppListSelectSuffix),
                EntityType = EntityType.Select,
                Attributes = new SelectStateChangedEventMessageDataAttributes
                {
                    State = MapSelect(power),
                    CurrentOption = appState?.ActiveApp,
                    Options = appState?.Options
                }
            };

            yield return new MediaPlayerEntityStateChanged
            {
                EntityId = entityId.GetIdentifier(EntityType.MediaPlayer),
                EntityType = EntityType.MediaPlayer,
                Attributes = new DeltaMediaPlayerStateChangedEventMessageDataAttributes
                {
                    State = MapMediaPlayer(power, media?.Playback),
                    MediaTitle = media?.Title,
                    MediaDuration = (uint?)media?.Duration,
                    MediaPosition = (uint?)media?.Position,
                    MediaPositionUpdatedAt = media?.PositionUpdatedAt,
                    SourceList = apps is null ? null : GetSourceList(apps)
                }
            };
        }
    }

    protected override ValueTask<SetupDriverUserDataResult> OnSetupDriverUserDataConfirmAsync(System.Net.WebSockets.WebSocket socket, SetDriverUserDataMsg payload, string wsId, CancellationToken cancellationToken)
        => ValueTask.FromResult(SetupDriverUserDataResult.Finalized);

    protected override async ValueTask<SetupDriverUserDataResult> HandleEntityReconfigured(System.Net.WebSockets.WebSocket socket,
        SetDriverUserDataMsg payload,
        string wsId,
        AdbConfigurationItem configurationItem,
        CancellationToken cancellationToken)
    {
        var ipAddress = payload.MsgData.InputValues![AdbTvServerConstants.IpAddressKey];
        var port = payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.PortKey, out var portValue)
            && int.TryParse(portValue, NumberStyles.Integer, NumberFormatInfo.InvariantInfo, out var parsedPort)
            ? parsedPort
            : 5555;
        var manufacturer = payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.Manufacturer, out var manufacturerValue)
            && Manufacturer.TryParse(manufacturerValue, out var parsedManufacturer)
            ? parsedManufacturer
            : Manufacturer.Android;
        var allowReauth = !payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.AllowReauthKey, out var allowReauthValue)
            || !bool.TryParse(allowReauthValue, out var parsedAllowReauth) || parsedAllowReauth;

        var newConfigurationItem = configurationItem with { Host = ipAddress, Port = port, Manufacturer = manufacturer, AllowReauth = allowReauth };
        var configuration = await _configurationService.GetConfigurationAsync(cancellationToken);
        var maxWaitTime = payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.MaxMessageHandlingWaitTimeInSecondsKey, out var maxWaitTimeValue)
            && double.TryParse(maxWaitTimeValue, NumberStyles.Float, NumberFormatInfo.InvariantInfo, out var parsedMaxWaitTime)
            ? parsedMaxWaitTime
            : 9.5;
        var pollingIntervalSeconds = GetPollingIntervalSeconds(
            payload.MsgData.InputValues.GetValueOrDefault(AdbTvServerConstants.PollingIntervalSecondsKey),
            configuration.GlobalConfiguration.PollingIntervalSeconds);
        configuration = configuration with
        {
            GlobalConfiguration = configuration.GlobalConfiguration with
            {
                MaxMessageHandlingWaitTimeInSeconds = maxWaitTime,
                PollingIntervalSeconds = pollingIntervalSeconds
            }
        };
        configuration.Entities.Remove(configurationItem);
        configuration.Entities.Add(newConfigurationItem);
        await _configurationService.UpdateConfigurationAsync(configuration, cancellationToken);
        _pollingIntervalSeconds = pollingIntervalSeconds;

        var oldKey = new AdbTvClientKey(configurationItem.Host, configurationItem.MacAddress, configurationItem.Port, configurationItem.Manufacturer, configurationItem.AllowReauth, configurationItem.PairedDeviceGuid);
        var newKey = new AdbTvClientKey(newConfigurationItem.Host, newConfigurationItem.MacAddress, newConfigurationItem.Port, newConfigurationItem.Manufacturer, newConfigurationItem.AllowReauth, newConfigurationItem.PairedDeviceGuid);
        if (!oldKey.Equals(newKey))
        {
            RemoteStates.TryRemove(oldKey, out _);
            await _adbTvClientFactory.TryRemoveClientAsync(oldKey);
        }

        if (!await CheckClientApprovedAsync(wsId, configurationItem.EntityId, cancellationToken))
        {
            await SendMessageAsync(socket, AdbTvResponsePayloadHelpers.CreateDeviceSetupChangeUserInputResponsePayload(),
                wsId, cancellationToken);
            return SetupDriverUserDataResult.Handled;
        }

        return await GetSetupResultForClient(wsId, configurationItem.EntityId, cancellationToken);
    }

    protected override async ValueTask<RestoreResult> HandleRestoreFromBackupAsync(string wsId, string jsonRestoreData, CancellationToken cancellationToken)
    {
        try
        {
            var backupData = JsonSerializer.Deserialize(jsonRestoreData, AdbJsonSerializerContext.Default.BackupData);
            if (backupData is null)
            {
                _logger.BackupDataNullDuringRestore(wsId);
                return RestoreResult.Failure;
            }

            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract // source generated deserialize doesn't care about default values
            var restoredConfiguration = backupData.Configuration.GlobalConfiguration is null
                ? backupData.Configuration with { GlobalConfiguration = new AdbGlobalConfiguration() }
                : backupData.Configuration;
            await _configurationService.UpdateConfigurationAsync(restoredConfiguration, cancellationToken);
            _pollingIntervalSeconds = GetPollingIntervalSeconds(restoredConfiguration.GlobalConfiguration.PollingIntervalSeconds);
            await _adbTvClientFactory.ReplacePrivateKeyAsync(Convert.FromBase64String(backupData.PrivateKey), cancellationToken);
            return RestoreResult.Success;
        }
        catch (Exception e)
        {
            _logger.ExceptionDuringRestore(e, wsId);
            return RestoreResult.Failure;
        }
    }

    protected override async ValueTask<SetupDriverUserDataResult> HandleCreateNewEntity(System.Net.WebSockets.WebSocket socket, SetDriverUserDataMsg payload, string wsId, CancellationToken cancellationToken)
    {
        var configuration = await _configurationService.GetConfigurationAsync(cancellationToken);
        var driverMetadata = await _configurationService.GetDriverMetadataAsync(cancellationToken);
        var ipAddress = payload.MsgData.InputValues![AdbTvServerConstants.IpAddressKey];
        var macAddress = payload.MsgData.InputValues[AdbTvServerConstants.MacAddressKey];
        var entityName = payload.MsgData.InputValues.GetStringValueOrDefault(AdbTvServerConstants.EntityName, $"{driverMetadata.Name["en"]} {ipAddress}");
        var port = payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.PortKey, out var portValue)
            && int.TryParse(portValue, NumberStyles.Integer, NumberFormatInfo.InvariantInfo, out var parsedPort)
            ? parsedPort
            : 5555;
        var maxWaitTime = payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.MaxMessageHandlingWaitTimeInSecondsKey, out var maxWaitTimeValue)
            && double.TryParse(maxWaitTimeValue, NumberStyles.Float, NumberFormatInfo.InvariantInfo, out var parsedMaxWaitTime)
            ? parsedMaxWaitTime
            : 9.5;
        var pollingIntervalSeconds = GetPollingIntervalSeconds(
            payload.MsgData.InputValues.GetValueOrDefault(AdbTvServerConstants.PollingIntervalSecondsKey),
            configuration.GlobalConfiguration.PollingIntervalSeconds);
        var manufacturer = payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.Manufacturer, out var manufacturerValue)
            && Manufacturer.TryParse(manufacturerValue, out var parsedManufacturer)
            ? parsedManufacturer
            : Manufacturer.Android;
        var allowReauth = !payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.AllowReauthKey, out var allowReauthValue)
            || !bool.TryParse(allowReauthValue, out var parsedAllowReauth) || parsedAllowReauth;

        // A non-empty pairing code means the user wants wireless-debugging pairing (Android 11+)
        // instead of the manual on-device approval-dialog flow. Pairing itself is the approval —
        // there's no separate dialog to wait for — so this path skips CheckClientApprovedAsync
        // (which dials the static, likely-stale Port field directly) entirely and instead
        // verifies connectivity through the factory further down, which re-resolves the actual
        // current connect port via mDNS using the GUID pairing just returned.
        string? pairedDeviceGuid = null;
        if (payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.PairingCodeKey, out var pairingCode)
            && !string.IsNullOrWhiteSpace(pairingCode))
        {
            if (!payload.MsgData.InputValues.TryGetValue(AdbTvServerConstants.PairingPortKey, out var pairingPortValue)
                || !int.TryParse(pairingPortValue, NumberStyles.Integer, NumberFormatInfo.InvariantInfo, out var pairingPort))
            {
                await SendMessageAsync(socket, AdbTvResponsePayloadHelpers.CreateDeviceSetupChangeUserInputResponsePayload(),
                    wsId, cancellationToken);
                return SetupDriverUserDataResult.Handled;
            }

            try
            {
                var authKey = await _adbTvClientFactory.GetOrCreateAuthKey(cancellationToken);
                _logger.PairingCodeSubmitted(wsId, ipAddress, pairingPort);

                // AdbPairing.PairAsync has no internal timeout of its own — it relies entirely on
                // this token. Setup-step messages get an otherwise-unbounded token (canceled only
                // by client disconnect or app shutdown), so an unreachable/stuck device would hang
                // here until the remote's own client gives up and drops the WS connection first,
                // leaving the device in a "half paired" state with no error ever sent back. Bound
                // it ourselves so a stuck pairing fails fast with a real error instead.
                using var pairingTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                pairingTimeoutCts.CancelAfter(PairingTimeout);
                var pairingResult = await AdbPairing.PairAsync(ipAddress, pairingPort, pairingCode, authKey, pairingTimeoutCts.Token);

                pairedDeviceGuid = pairingResult.PeerInfoType == PeerInfoType.AdbDeviceGuid
                    ? Encoding.UTF8.GetString(pairingResult.PeerInfoData)
                    : null;

                // Start the mDNS listener right now, explicitly, rather than leaving it to
                // whichever call happens to resolve this device first (the connectivity check
                // just below would trigger it anyway, implicitly — this just makes the "we now
                // know a paired device exists" moment the explicit trigger instead).
                if (pairedDeviceGuid is not null)
                    await _adbMdnsDiscovery.EnsureStartedAsync(cancellationToken);
            }
            catch (Exception e)
            {
                _logger.PairingFailed(e, wsId);
                await SendMessageAsync(socket, AdbTvResponsePayloadHelpers.CreateDeviceSetupChangeUserInputResponsePayload(),
                    wsId, cancellationToken);
                return SetupDriverUserDataResult.Handled;
            }
        }

        configuration = configuration with
        {
            GlobalConfiguration = configuration.GlobalConfiguration with
            {
                MaxMessageHandlingWaitTimeInSeconds = maxWaitTime,
                PollingIntervalSeconds = pollingIntervalSeconds
            }
        };

        var entity = configuration.Entities.FirstOrDefault(x => x.EntityId.Equals(macAddress, StringComparison.OrdinalIgnoreCase));
        AdbTvClientKey? oldKey = null;
        if (entity is null)
        {
            _logger.AddingConfigurationForDevice(macAddress);
            entity = new AdbConfigurationItem
            {
                Host = ipAddress,
                MacAddress = macAddress,
                Port = port,
                EntityName = entityName,
                EntityId = macAddress,
                Manufacturer = manufacturer,
                AllowReauth = allowReauth,
                PairedDeviceGuid = pairedDeviceGuid
            };
        }
        else
        {
            _logger.UpdatingConfigurationForDevice(macAddress);
            oldKey = new AdbTvClientKey(entity.Host, entity.MacAddress, entity.Port, entity.Manufacturer, entity.AllowReauth, entity.PairedDeviceGuid);
            configuration.Entities.Remove(entity);
            entity = entity with
            {
                Host = ipAddress,
                MacAddress = macAddress,
                Port = port,
                EntityName = entityName,
                AllowReauth = allowReauth,
                PairedDeviceGuid = pairedDeviceGuid ?? entity.PairedDeviceGuid
            };
        }

        configuration.Entities.Add(entity);

        await _configurationService.UpdateConfigurationAsync(configuration, cancellationToken);
        _pollingIntervalSeconds = pollingIntervalSeconds;

        if (oldKey is { } oldKeyValue)
        {
            var newKey = new AdbTvClientKey(entity.Host, entity.MacAddress, entity.Port, entity.Manufacturer, entity.AllowReauth, entity.PairedDeviceGuid);
            if (!oldKeyValue.Equals(newKey))
            {
                await _adbTvClientFactory.TryRemoveClientAsync(oldKeyValue);
                RemoteStates.TryRemove(oldKeyValue, out _);
            }
        }

        if (pairedDeviceGuid is null && !await CheckClientApprovedAsync(wsId, entity.EntityId, cancellationToken))
        {
            await SendMessageAsync(socket, AdbTvResponsePayloadHelpers.CreateDeviceSetupChangeUserInputResponsePayload(),
                wsId, cancellationToken);
            return SetupDriverUserDataResult.Handled;
        }

        return await GetSetupResultForClient(wsId, entity.EntityId, cancellationToken);
    }

    private async ValueTask<SetupDriverUserDataResult> GetSetupResultForClient(string wsId, string entityId, CancellationToken cancellationToken)
    {
        if (await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken) is null)
        {
            _logger.DeviceNotOnlineDuringSetupResult(wsId, entityId);
            return SetupDriverUserDataResult.Error;
        }

        _reportedPowerStates[entityId] = PowerState.On;
        return SetupDriverUserDataResult.Finalized;
    }

    protected override MediaPlayerEntityCommandMsgData<AdbMediaPlayerCommandId>? DeserializeMediaPlayerCommandPayload(JsonDocument jsonDocument)
        => jsonDocument.Deserialize(AdbJsonSerializerContext.Default.MediaPlayerEntityCommandMsgDataAdbMediaPlayerCommandId);

    protected override async ValueTask<string> GetJsonBackupDataAsync(CancellationToken cancellationToken)
    {
        var config = await _configurationService.GetConfigurationAsync(cancellationToken);
        var privateKey = AdbTvClientFactory.GetAdbKeyPath();
        if (!File.Exists(privateKey))
        {
            _logger.AdbPrivateKeyNotFoundForBackup(privateKey);
            throw new FileNotFoundException("No private key found for backup.", privateKey);
        }

        return JsonSerializer.Serialize(new BackupData(config,
                Convert.ToBase64String(await File.ReadAllBytesAsync(privateKey, cancellationToken))),
            AdbJsonSerializerContext.Default.BackupData);
    }

    protected override async ValueTask<SettingsPage> CreateNewEntitySettingsPageAsync(CancellationToken cancellationToken)
    {
        var configuration = await _configurationService.GetConfigurationAsync(cancellationToken);
        return CreateSettingsPage(
            null,
            configuration.GlobalConfiguration.MaxMessageHandlingWaitTimeInSeconds ?? 9.5,
            GetPollingIntervalSeconds(configuration.GlobalConfiguration.PollingIntervalSeconds));
    }

    protected override async ValueTask<SettingsPage> CreateReconfigureEntitySettingsPageAsync(AdbConfigurationItem adbConfigurationItem, CancellationToken cancellationToken)
    {
        var configuration = await _configurationService.GetConfigurationAsync(cancellationToken);
        var settingsPage = CreateSettingsPage(
            adbConfigurationItem,
            configuration.GlobalConfiguration.MaxMessageHandlingWaitTimeInSeconds ?? 9.5,
            GetPollingIntervalSeconds(configuration.GlobalConfiguration.PollingIntervalSeconds));
        return settingsPage with
        {
            Settings =
            [
                .. settingsPage.Settings.Where(static x =>
                    !x.Id.Equals(AdbTvServerConstants.MacAddressKey, StringComparison.OrdinalIgnoreCase) &&
                    !x.Id.Equals(AdbTvServerConstants.EntityName, StringComparison.OrdinalIgnoreCase))
            ]
        };
    }

    private static SettingsPage CreateSettingsPage(AdbConfigurationItem? configurationItem, double maxMessageHandlingWaitTimeInSeconds, ushort pollingIntervalSeconds)
    {
        return new SettingsPage
        {
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = configurationItem is null ? "Add a new device" : "Reconfigure device" },
            Settings = [
                new Setting
                {
                    Id = AdbTvServerConstants.EntityName,
                    Field = new SettingTypeText
                    {
                        Text = new ValueRegex()
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Enter the name of the TV (optional)" }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.MacAddressKey,
                    Field = new SettingTypeText
                    {
                        Text = new ValueRegex
                        {
                            RegEx = AdbTvServerConstants.MacAddressRegex
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Enter the MAC address of the TV (mandatory)" }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.Manufacturer,
                    Field = new SettingTypeDropdown
                    {
                        Dropdown = new SettingTypeDropdownInner
                        {
                            Items =
                            [
                                .. Manufacturer.GetValues().Select(static x => new SettingTypeDropdownItem
                                {
                                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = x.ToStringFast(true) }, Value = x.ToStringFast()
                                })
                            ],
                            Value = configurationItem?.Manufacturer.ToStringFast()
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Select the manufacturer" }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.IpAddressKey,
                    Field = new SettingTypeText
                    {
                        Text = new ValueRegex
                        {
                            RegEx = AdbTvServerConstants.IpAddressRegex,
                            Value = configurationItem?.Host
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Enter the IP address of the TV (mandatory)" }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.PortKey,
                    Field = new SettingTypeText
                    {
                        Text = new ValueRegex
                        {
                            RegEx = AdbTvServerConstants.PortRegex,
                            Value = configurationItem?.Port.ToString(CultureInfo.InvariantCulture) ?? "5555"
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Enter the ADB port of the TV (mandatory unless using Wireless Debugging)" }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.PairingCodeKey,
                    Field = new SettingTypeText
                    {
                        Text = new ValueRegex
                        {
                            RegEx = AdbTvServerConstants.PairingCodeRegex
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Pairing Code"
                    }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.PairingCodeKey + "Label",
                    Field = new SettingTypeLabel
                    {
                        Label = new SettingTypeLabelItem
                        {
                            Value = [with(StringComparer.Ordinal)]
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "To use Wireless debugging pairing instead of a manual on-device approval, enter the 6-digit " +
                                 "code from Developer Options → Wireless debugging → \"Pair device with pairing code\" (leave empty otherwise)"
                    }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.PairingPortKey,
                    Field = new SettingTypeText
                    {
                        Text = new ValueRegex
                        {
                            RegEx = AdbTvServerConstants.PortRegex
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Pairing Port"
                    }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.PairingPortKey + "Label",
                    Field = new SettingTypeLabel
                    {
                        Label = new SettingTypeLabelItem
                        {
                            Value = [with(StringComparer.Ordinal)]
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Required only if a pairing code was entered above: the pairing port shown on the same wireless-pairing screen"
                    }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.MaxMessageHandlingWaitTimeInSecondsKey,
                    Field = new SettingTypeNumber
                    {
                        Number = new SettingTypeNumberInner
                        {
                            Value = maxMessageHandlingWaitTimeInSeconds,
                            Min = 0.1,
                            Max = 9.5,
                            Decimals = 1
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Enter the max wait time for a message to be processed (global setting)" }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.PollingIntervalSecondsKey,
                    Field = new SettingTypeNumber
                    {
                        Number = new SettingTypeNumberInner
                        {
                            Value = pollingIntervalSeconds,
                            Min = AdbTvServerConstants.MinPollingIntervalSeconds,
                            Max = AdbTvServerConstants.MaxPollingIntervalSeconds,
                            Decimals = 0
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "ADB state polling interval in seconds (global setting)"
                    }
                },
                new Setting
                {
                    Id = AdbTvServerConstants.AllowReauthKey,
                    Field = new SettingTypeCheckbox
                    {
                        Checkbox = new SettingTypeCheckboxInner
                        {
                            Value = configurationItem?.AllowReauth ?? false
                        }
                    },
                    Label = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Check to allow auto-prompt on device if pairing is lost or repeatedly fails (disabled requires manual re-setup)" }
                }
            ]
        };
    }

    private static ushort GetPollingIntervalSeconds(string? pollingIntervalValue, ushort? fallback)
        => pollingIntervalValue is not null
            && ushort.TryParse(pollingIntervalValue, NumberFormatInfo.InvariantInfo, out var parsedPollingInterval)
                ? GetPollingIntervalSeconds(parsedPollingInterval)
                : GetPollingIntervalSeconds(fallback);

    private static ushort GetPollingIntervalSeconds(ushort? pollingIntervalSeconds)
        => Math.Clamp(
            pollingIntervalSeconds ?? 5,
            AdbTvServerConstants.MinPollingIntervalSeconds,
            AdbTvServerConstants.MaxPollingIntervalSeconds);

    protected override FrozenSet<EntityType> SupportedEntityTypes { get; } = [EntityType.MediaPlayer, EntityType.Remote, EntityType.Select];
}

file sealed class ReadOnlyMemoryCharComparer : IEqualityComparer<ReadOnlyMemory<char>>
{
    public static readonly ReadOnlyMemoryCharComparer Instance = new();

    public bool Equals(ReadOnlyMemory<char> x, ReadOnlyMemory<char> y)
        => x.IsEmpty == y.IsEmpty && x.Length == y.Length && x.Span.Equals(y.Span, StringComparison.Ordinal);

    public int GetHashCode(ReadOnlyMemory<char> obj)
        => HashCode.Combine(obj.IsEmpty, obj.Length, string.GetHashCode(obj.Span, StringComparison.Ordinal));
}
