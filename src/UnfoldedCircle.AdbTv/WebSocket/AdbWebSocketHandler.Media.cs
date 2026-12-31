using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

using Theodicean.SharpAdb.Services;

using UnfoldedCircle.AdbTv.AdbTv;
using UnfoldedCircle.AdbTv.Configuration;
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
    /// <summary>After a seek, until the app has loaded. Follows an action of the user, so it doesn't depend on the polling interval.</summary>
    private static readonly TimeSpan LoadingCheckInterval = TimeSpan.FromSeconds(1);

    /// <summary>If loading takes longer, the next poll reports it.</summary>
    private const int MaxLoadingChecks = 30;

    private readonly ConcurrentDictionary<string, EntityMediaState> _entityMediaStates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Starting the helper takes about a second, the first time it is uploaded as well. The setup waits for it.</summary>
    private static readonly TimeSpan SeekAccessTimeout = TimeSpan.FromSeconds(10);

    /// <summary>More than one device can be checked at the same time, and all are in one configuration.</summary>
    private readonly SemaphoreSlim _seekAccessLock = new(1, 1);

    /// <summary>Asks the device if it allows seeking, and saves the answer in its configuration.</summary>
    private async Task<bool?> CheckSeekAccessAsync(string entityId, AdbTvClientHolder holder, CancellationToken cancellationToken)
    {
        if (!AppNamesHelper.IsAvailable)
            return null;

        bool? canSeek = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SeekAccessTimeout);
            canSeek = MediaSession.ParseAccess(await ExecuteHelperAsync(holder, "uc.adbtv.MediaSession access", timeout.Token));
            _logger.SeekAccessChecked(entityId, canSeek);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.FailedToCheckSeekAccess(e, entityId);
        }

        await _seekAccessLock.WaitAsync(cancellationToken);
        try
        {
            var configuration = await _configurationService.GetConfigurationAsync(cancellationToken);
            var index = configuration.Entities.FindIndex(x => x.EntityId.AsSpan().Equals(entityId.AsSpan().GetBaseIdentifier(), StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && configuration.Entities[index].CanSeek != canSeek)
            {
                // A new list, because the current one can be in use.
                List<AdbConfigurationItem> entities = [.. configuration.Entities];
                entities[index] = entities[index] with { CanSeek = canSeek };
                await _configurationService.UpdateConfigurationAsync(configuration with { Entities = entities }, cancellationToken);
            }
        }
        finally
        {
            _seekAccessLock.Release();
        }

        return canSeek;
    }

    /// <summary>
    /// <see langword="false"/> only if the device doesn't allow it. Devices that were set up before this was stored are asked
    /// here.
    /// </summary>
    private async ValueTask<bool> CanSeekAsync(string wsId, string entityId, EntityMediaState state, AdbTvClientHolder? holder, CancellationToken cancellationToken)
    {
        var canSeek = (await GetEntitiesAsync(wsId, cancellationToken))
            ?.Find(x => x.EntityId.AsSpan().Equals(entityId.AsSpan().GetBaseIdentifier(), StringComparison.OrdinalIgnoreCase))
            ?.CanSeek;
        if (canSeek is null && holder is not null && !state.IsAccessChecked)
        {
            canSeek = await CheckSeekAccessAsync(entityId, holder, cancellationToken);
            state.IsAccessChecked = true;
        }

        return canSeek is not false;
    }

    private bool IsChoosingPosition(string entityId)
        => _entityMediaStates.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(entityId.AsSpan().GetBaseIdentifier(), out var state)
            && state.IsChoosing;

    private void ForgetMedia(ReadOnlySpan<char> baseEntityId)
    {
        if (_entityMediaStates.GetAlternateLookup<ReadOnlySpan<char>>().TryRemove(baseEntityId, out var state))
            state.DropChoice();
    }

    private void ForgetAllMedia()
    {
        foreach (var baseEntityId in _entityMediaStates.Keys)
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
        EntityMediaState state,
        AdbTvClientHolder? holder,
        PowerState power,
        string? foregroundPackage,
        bool forceEmit,
        CancellationToken cancellationToken)
    {
        if (!AppNamesHelper.IsAvailable || !await CanSeekAsync(wsId, entityId, state, power is PowerState.On ? holder : null, cancellationToken))
            return;

        var checkDuration = false;
        if (holder is null || foregroundPackage is null)
        {
            state.ClearSession();
        }
        else
        {
            var startTimestamp = Stopwatch.GetTimestamp();
            var output = (await holder.Connection.ExecuteAsync(MediaSession.Command, cancellationToken)).Stdout;
            if (MediaSession.TryParse(output, foregroundPackage, out var session))
                checkDuration = state.SetSession(foregroundPackage, session, Stopwatch.GetElapsedTime(startTimestamp));
            else
                state.ClearSession();
        }

        if (checkDuration)
        {
            var (duration, title) = MediaSession.ParseDuration(
                await ExecuteHelperAsync(holder!, $"uc.adbtv.MediaSession duration {foregroundPackage}", cancellationToken));
            state.SetDuration(duration, title);
        }

        await state.SendOrder.WaitAsync(cancellationToken);
        try
        {
            if (state.GetUpdate(forceEmit) is { } update)
                await SendMediaAsync(socket, wsId, entityId, power, update, cancellationToken);
        }
        finally
        {
            state.SendOrder.Release();
        }
    }

    private Task SendMediaAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string entityId,
        PowerState power,
        in MediaUpdate update,
        CancellationToken cancellationToken)
    {
        var (media, previous) = update;
        return SendMessageAsync(socket,
            ResponsePayloadHelpers.CreateMediaPlayerStateChangedResponsePayload(
                new DeltaMediaPlayerStateChangedEventMessageDataAttributes
                {
                    State = media.Playback == previous?.Playback ? null : MapMediaPlayer(power, media.Playback),
                    MediaTitle = string.Equals(media.Title, previous?.Title, StringComparison.Ordinal) ? null : media.Title,
                    MediaDuration = media.Duration == previous?.Duration ? null : (uint)media.Duration,
                    // Always, even if it is the same: the Remote counts from the last position it got, so after a pause it
                    // would be ahead otherwise.
                    MediaPosition = (uint)media.Position,
                    MediaPositionUpdatedAt = media.PositionUpdatedAt
                },
                entityId),
            wsId, cancellationToken);
    }

    /// <summary>
    /// Seeks once to the last chosen position, see <see cref="EntityMediaState"/>. The seek runs after the command has returned.
    /// </summary>
    private async ValueTask<EntityCommandResult> SeekAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string entityId,
        int position,
        CancellationToken cancellationToken)
    {
        if (!_entityMediaStates.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(entityId.AsSpan().GetBaseIdentifier(), out var state))
            return EntityCommandResult.Failure;

        await state.SendOrder.WaitAsync(cancellationToken);
        try
        {
            if (!state.TryChoose(position, out var choiceId, out var update))
                return EntityCommandResult.Failure;

            _ = SeekAfterDelayAsync(socket, wsId, entityId, state, choiceId, cancellationToken);
            if (update is { } changed)
                await SendMediaAsync(socket, wsId, entityId, PowerState.On, changed, cancellationToken);
        }
        finally
        {
            state.SendOrder.Release();
        }

        return EntityCommandResult.Other;
    }

    /// <summary>Until the next poll, the Remote would show the position where the app started, although it already plays.</summary>
    private async Task ReportWhenLoadedAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string entityId,
        EntityMediaState state,
        AdbTvClientHolder holder,
        int choiceId,
        string packageName,
        CancellationToken cancellationToken)
    {
        for (var check = 0; check < MaxLoadingChecks; check++)
        {
            await Task.Delay(LoadingCheckInterval, cancellationToken);
            await state.SendOrder.WaitAsync(cancellationToken);
            try
            {
                var startTimestamp = Stopwatch.GetTimestamp();
                var output = (await holder.Connection.ExecuteAsync(MediaSession.Command, cancellationToken)).Stdout;
                if (!MediaSession.TryParse(output, packageName, out var session))
                    return;

                var isLoading = state.IsLoading(choiceId, packageName, session, Stopwatch.GetElapsedTime(startTimestamp), out var update);
                if (update is { } changed)
                    await SendMediaAsync(socket, wsId, entityId, PowerState.On, changed, cancellationToken);

                if (!isLoading)
                    return;
            }
            finally
            {
                state.SendOrder.Release();
            }
        }
    }

    private async Task SeekAfterDelayAsync(
        System.Net.WebSockets.WebSocket socket,
        string wsId,
        string entityId,
        EntityMediaState state,
        int choiceId,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(EntityMediaState.SeekDelay, cancellationToken);
            string? packageName;
            MediaUpdate update;
            await state.SendOrder.WaitAsync(cancellationToken);
            try
            {
                if (!state.TryTakeChoice(choiceId, out packageName, out update))
                    return;

                await SendMediaAsync(socket, wsId, entityId, PowerState.On, update, cancellationToken);
            }
            finally
            {
                state.SendOrder.Release();
            }

            var holder = await TryGetAdbTvClientHolderAsync(wsId, entityId, false, cancellationToken);
            if (holder is null)
            {
                state.SeekCompleted(false);
                return;
            }

            var target = update.Media.Position;
            _logger.SeekingMedia(entityId, packageName, target);
            var output = await ExecuteHelperAsync(
                holder, string.Create(CultureInfo.InvariantCulture, $"uc.adbtv.MediaSession seek {packageName} {target * 1000L}"), cancellationToken);
            var isDone = output is not null && output.StartsWith("ok", StringComparison.Ordinal);
            state.SeekCompleted(isDone);
            if (!isDone)
                return;

            try
            {
                await ReportWhenLoadedAsync(socket, wsId, entityId, state, holder, choiceId, packageName, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The seek itself worked, so the position stays.
                _logger.FailedToCheckLoading(e, entityId);
            }
        }
        catch (OperationCanceledException)
        {
            // the Remote disconnected
        }
        catch (Exception e)
        {
            _logger.FailedToSeekMedia(e, entityId);
            state.SeekCompleted(false);
        }
        finally
        {
            // Still waiting if the Remote disconnected. The position would be held forever then.
            state.DropChoice(choiceId);
        }
    }
}
