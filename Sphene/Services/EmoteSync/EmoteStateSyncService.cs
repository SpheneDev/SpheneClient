using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.API.Data;
using Sphene.API.Dto.User;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using Sphene.WebAPI;

namespace Sphene.Services.EmoteSync;

/// <summary>
/// Sender side of the live emote state synchronization. Continuously samples the local
/// player's true emote/pose state straight from the game structs - which transparently
/// captures vanilla emotes, bypassed emotes, poses, sitting and furniture states alike,
/// without requiring BypassEmote or any other plugin - and publishes it to visible paired
/// users whenever it changes. A slow heartbeat plus resends on visible-set expansion close
/// the late-joiner hole: receivers always know the sender's current truth, which is what
/// makes redraw-loss recovery and end-of-emote detection safe instead of speculative.
///
/// Cost profile: one small struct read per 150 ms, a tuple comparison, and a few dozen
/// bytes of network traffic per actual state change. No hooks, no allocations in the loop.
/// </summary>
public sealed class EmoteStateSyncService : DisposableMediatorSubscriberBase, IHostedService
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    private readonly ILogger<EmoteStateSyncService> _logger;
    private readonly PairManager _pairManager;
    private readonly Lazy<ApiController> _apiController;
    private readonly IFramework _framework;
    private readonly IObjectTable _objectTable;
    private readonly IClientState _clientState;

    private EmoteStateSnapshot? _lastSentState;
    private DateTime _lastSampleUtc = DateTime.MinValue;
    private DateTime _lastSendUtc = DateTime.MinValue;
    private int _lastRecipientFingerprint;
    private bool _disposed;

    public EmoteStateSyncService(
        ILogger<EmoteStateSyncService> logger,
        PairManager pairManager,
        Lazy<ApiController> apiController,
        IFramework framework,
        IObjectTable objectTable,
        IClientState clientState,
        SpheneMediator mediator) : base(logger, mediator)
    {
        _logger = logger;
        _pairManager = pairManager;
        _apiController = apiController;
        _framework = framework;
        _objectTable = objectTable;
        _clientState = clientState;

        _framework.Update += OnFrameworkUpdate;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Debug surface: the last state this client transmitted, if any.</summary>
    public EmoteStateSnapshot? LastSentState => _lastSentState;
    public DateTime LastSendUtc => _lastSendUtc;

    private unsafe void OnFrameworkUpdate(IFramework framework)
    {
        if (_disposed) return;

        var now = DateTime.UtcNow;
        if (now - _lastSampleUtc < SampleInterval) return;
        _lastSampleUtc = now;

        try
        {
            if (!_clientState.IsLoggedIn) return;

            var player = _objectTable.LocalPlayer;
            if (player == null || !player.IsValid()) return;

            var address = player.Address;
            if (address == nint.Zero) return;

            var current = EmoteStateSnapshotNative.ReadFrom(address);

            var recipients = _pairManager.GetVisibleUsers();
            if (recipients.Count == 0)
            {
                // Nobody can see us - nothing to send, but reset the sent state so a later
                // appearance of recipients republishes the current state immediately.
                _lastSentState = null;
                _lastRecipientFingerprint = 0;
                return;
            }

            // Fingerprint the recipient set so a join+leave pair that keeps the count
            // stable is still detected as a change worth republishing for.
            var fingerprint = recipients.Count;
            foreach (var recipient in recipients)
            {
                fingerprint = (fingerprint * 31) + StringComparer.Ordinal.GetHashCode(recipient.UID);
            }

            var stateChanged = _lastSentState == null || !current.Equals(_lastSentState.Value);
            var recipientSetChanged = fingerprint != _lastRecipientFingerprint && _lastRecipientFingerprint != 0;
            var heartbeatDue = now - _lastSendUtc >= HeartbeatInterval;

            if (!stateChanged && !recipientSetChanged && !heartbeatDue)
            {
                _lastRecipientFingerprint = fingerprint;
                return;
            }

            _lastRecipientFingerprint = fingerprint;
            PublishState(current, recipients, stateChanged ? "change" : recipientSetChanged ? "visible-expand" : "heartbeat");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "EmoteStateSyncService: sampling failed");
        }
    }

    private void PublishState(EmoteStateSnapshot state, List<UserData> recipients, string reason)
    {
        _lastSentState = state;
        _lastSendUtc = DateTime.UtcNow;

        var dto = new EmoteStateUpdateDto(
            state.EmoteId,
            state.PoseType,
            state.CPoseState,
            state.Mode,
            state.ModeParam,
            DateTime.UtcNow.Ticks,
            recipients);

        if (string.Equals(reason, "change", StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "Emote state changed: emote={emote} poseType={pose} cpose={cpose} mode={mode}/{modeParam} idle={idle} - publishing to {count} recipients",
                state.EmoteId, state.PoseType, state.CPoseState, state.Mode, state.ModeParam, state.IsIdle, recipients.Count);
        }
        else
        {
            _logger.LogDebug("Emote state republish ({reason}): emote={emote} mode={mode}/{modeParam} to {count} recipients",
                reason, state.EmoteId, state.Mode, state.ModeParam, recipients.Count);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _apiController.Value.EmoteStateUpdate(dto).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EmoteStateSyncService: publish failed");
            }
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _framework.Update -= OnFrameworkUpdate;
        }
        base.Dispose(disposing);
    }
}
