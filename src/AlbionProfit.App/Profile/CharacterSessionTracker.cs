using AlbionProfit.App.Journal;

using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.Profile;

public sealed class CharacterChangedEventArgs : EventArgs
{
    public CharacterChangedEventArgs(string characterName) => CharacterName = characterName;

    public string CharacterName { get; }
}

public sealed record EventStamp(string CharacterName, string SessionId, string Kind, DateTimeOffset Timestamp);

/// <summary>Source of in-game character changes; the ported capture implements this later.</summary>
public interface ICharacterChangeSource
{
    event EventHandler<CharacterChangedEventArgs>? CharacterChanged;
}

/// <summary>Used by tests and manual characters before a capture exists.</summary>
public sealed class ManualCharacterChangeSource : ICharacterChangeSource
{
    public event EventHandler<CharacterChangedEventArgs>? CharacterChanged;

    public void Raise(string characterName) =>
        CharacterChanged?.Invoke(this, new CharacterChangedEventArgs(characterName));
}

/// <summary>
/// Owns the active character and its session. A detected in-game change always wins
/// over a manual pin: it closes the previous character's session, opens a new one,
/// updates the header selection, refreshes the hot set and stamps later events.
/// </summary>
public sealed class CharacterSessionTracker : IDisposable
{
    private readonly ProfileStore _profiles;
    private readonly ProfileViewModel _viewModel;
    private readonly JournalService _journal;
    private readonly Action _hotSetRefresher;
    private ICharacterChangeSource? _source;
    // Character and session are one immutable value swapped with a single assignment. Two
    // separate fields let a capture thread read a new character with the old session id.
    private sealed record Identity(string Character, string SessionId);
    private Identity _identity = new("", "");
    private bool _captureActive;
    private readonly SemaphoreSlim _switchGate = new(1, 1);

    // A detected change that cannot take the switch gate within SwitchWaitTimeout (for
    // example while a journal import or retention pass holds it) must not be discarded:
    // later trades and loot would be stamped to the old character. Keep the latest name
    // and retry it from the finally of the switch that releases the gate. The retry is
    // bounded so a chain of busy switches can never spin forever.
    private const int MaxDeferredRetries = 1;
    private readonly object _deferredLock = new();
    private string? _deferredDetectedName;
    private int _deferredRetries;
    private int _deferredRetryLaunches;

    public CharacterSessionTracker(
        ProfileStore profiles,
        ProfileViewModel viewModel,
        JournalService journal,
        Action hotSetRefresher)
    {
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _hotSetRefresher = hotSetRefresher ?? throw new ArgumentNullException(nameof(hotSetRefresher));
    }

    public CharacterSessionTracker(
        ProfileStore profiles,
        ProfileViewModel viewModel,
        JournalStore journal,
        Action hotSetRefresher)
        : this(profiles, viewModel, new JournalService(journal), hotSetRefresher)
    {
    }

    public string CurrentCharacter => _identity.Character;

    public string CurrentSessionId => _identity.SessionId;

    /// <summary>One read of the character/session pair for decode-time stamping.</summary>
    public (string Character, string SessionId) CurrentIdentity
    {
        get { var identity = _identity; return (identity.Character, identity.SessionId); }
    }

    public bool IsCaptureActive => _captureActive;

    public event EventHandler<CharacterChangedEventArgs>? CharacterSwitched;

    /// <summary>
    /// Test seam: invoked synchronously on the switching thread immediately after the
    /// single identity record is swapped. Lets a decode reader observe the exact swap
    /// instant deterministically, without relying on scheduler timing or sleeps.
    /// </summary>
    internal Action<string, string>? IdentitySwapped { get; set; }

    /// <summary>
    /// Test-only seam: invoked synchronously with the pending (character, session) pair
    /// immediately BEFORE the single immutable identity assignment. Production never sets
    /// this. It models the gap between the legacy implementation's two writes so a test can
    /// stage a torn identity (new character, old session) through the real switch path and
    /// prove the torn-pair detector is not vacuous; the untouched single-assignment path
    /// below never produces such a pair.
    /// </summary>
    internal Action<string, string>? IdentityWriteProbe { get; set; }

    /// <summary>Test-only: writes both halves of the identity so a test can recreate the
    /// legacy two-write sequence (character first, session second) via IdentityWriteProbe.</summary>
    internal void WriteIdentityForTest(string character, string session) =>
        _identity = new Identity(character, session);

    /// <summary>
    /// Test-only seam: how long SwitchAsync waits for the gate before treating it as busy.
    /// Production leaves the 2 s default; a test shortens it so a held gate deterministically
    /// forces the defer/retry path without a real-time sleep.
    /// </summary>
    internal TimeSpan SwitchWaitTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Test-only seam: awaited on the switching thread immediately after the switch gate is
    /// acquired, before any profile or journal work. Lets a test hold the gate with a
    /// TaskCompletionSource barrier and release it deterministically.
    /// </summary>
    internal Func<Task>? SwitchGateEnteredHook { get; set; }

    /// <summary>Test-only: cumulative number of deferred retries actually launched.</summary>
    internal int DeferredRetryLaunches
    {
        get { lock (_deferredLock) return _deferredRetryLaunches; }
    }

    /// <summary>Raised after a profile save so views can refresh derived character data.</summary>
    public event EventHandler? CharacterUpdated;

    /// <summary>Raises <see cref="CharacterUpdated"/> after a successful profile save.</summary>
    public void NotifyCharacterUpdated() => CharacterUpdated?.Invoke(this, EventArgs.Empty);

    public void ListenTo(ICharacterChangeSource source)
    {
        if (_source is not null) _source.CharacterChanged -= Source_CharacterChanged;
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _source.CharacterChanged += Source_CharacterChanged;
        _captureActive = true;
    }

    public Task StartWithCharacterAsync(string name) => SwitchAsync(name, detected: false);

    /// <summary>Manual selection from the header switcher.</summary>
    public Task ManualSwitchAsync(string name) => SwitchAsync(name, detected: false);

    /// <summary>Detected by the capture; cannot be overridden by a manual pin.</summary>
    public async Task DetectedChangeAsync(string name)
    {
        // Only lock manual switching once the profile actually accepted the detected
        // identity. Setting the flag before the switch used to strand manual selection
        // forever when the detected name was not in the profile (SwitchAsync returns
        // without switching in that case).
        await SwitchAsync(name, detected: true).ConfigureAwait(false);
        var identity = _identity;
        if (identity.SessionId.Length > 0 && string.Equals(identity.Character, name, StringComparison.Ordinal))
            _captureActive = true;
    }

    public async void DetectedChange(string name)
    {
        try { await DetectedChangeAsync(name).ConfigureAwait(false); }
        catch (Exception exception) { CaptureLog.WriteError(typeof(CharacterSessionTracker), exception); }
    }

    /// <summary>Capture stopped: release the detected identity so manual switching works again.</summary>
    public void StopCapture()
    {
        if (_source is not null) _source.CharacterChanged -= Source_CharacterChanged;
        _source = null;
        _captureActive = false;
    }

    /// <summary>
    /// Closes the current session for a graceful shutdown; no further entries are stamped.
    /// Takes the same gate as a switch so a close cannot race an in-flight switch that
    /// would otherwise open a fresh session after shutdown has already checkpointed.
    /// </summary>
    public async Task CloseActiveSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_identity.SessionId.Length == 0) return;
        if (!await _switchGate.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false))
        {
            // A stuck switch must not hang shutdown; the store now rejects entries
            // with an empty session id, so later queued handlers cannot write facts.
            CaptureLog.WriteWarn(typeof(CharacterSessionTracker), "Session close timed out waiting for a switch.");
            _identity = _identity with { SessionId = "" };
            return;
        }
        try
        {
            var identity = _identity;
            if (identity.SessionId.Length == 0) return;
            await _journal.CloseSessionAsync(identity.Character, identity.SessionId,
                    DateTimeOffset.UtcNow, cancellationToken)
                .ConfigureAwait(false);
            _identity = _identity with { SessionId = "" };
        }
        finally
        {
            _switchGate.Release();
        }
    }

    /// <summary>Stamps any trade, loot or storage event with the active character and session.</summary>
    public EventStamp Stamp(string eventKind)
    {
        var identity = _identity;
        return new(identity.Character, identity.SessionId, eventKind, DateTimeOffset.UtcNow);
    }

    private async Task SwitchAsync(string name, bool detected)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!await _switchGate.WaitAsync(SwitchWaitTimeout).ConfigureAwait(false))
        {
            if (detected)
            {
                // Keep the latest detection and retry it once the gate is released. Dropping
                // it here would stamp later trades/loot to the character that just left.
                DeferDetectedSwitch(name);
            }
            else
            {
                CaptureLog.WriteWarn(typeof(CharacterSessionTracker),
                    $"Character switch to '{name}' timed out waiting for a previous switch; identity unchanged.");
            }
            return;
        }
        try
        {
            if (SwitchGateEnteredHook is not null)
                await SwitchGateEnteredHook().ConfigureAwait(false);

            if (AppServices.ShutdownRequested) return;
            // Manual pinning is allowed only while no capture is driving identity.
            if (!detected && _captureActive) return;
            var current = _identity;
            if (string.Equals(name, current.Character, StringComparison.Ordinal) && current.SessionId.Length > 0)
            {
                if (detected) ResetDeferredRetries();
                return;
            }

            var state = await _profiles.LoadStateAsync().ConfigureAwait(false);
            if (!state.Characters.Any(c => string.Equals(c.Name, name, StringComparison.Ordinal)))
            {
                if (detected) ResetDeferredRetries();
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var previousIdentity = current;
            var newSession = $"{name}|{now:O}|{Guid.NewGuid():N}";
            // Swap the whole identity in one assignment so a decode reader can never see
            // the new character paired with the old session id. The probe (null in
            // production) sits at the commit point so a test can stage the legacy torn
            // write between the two logical fields; it never runs in the real app.
            IdentityWriteProbe?.Invoke(name, newSession);
            _identity = new Identity(name, newSession);
            IdentitySwapped?.Invoke(name, newSession);
            try
            {
                if (previousIdentity.SessionId.Length > 0)
                    await _journal.CloseSessionAsync(previousIdentity.Character, previousIdentity.SessionId, now)
                        .ConfigureAwait(false);
                await _journal.StartSessionAsync(name, newSession, now).ConfigureAwait(false);
                await _profiles.SetActiveAsync(name).ConfigureAwait(false);
                // A close may have timed out waiting for this gate while shutdown began.
                // Do not leave the session this switch just opened running.
                if (AppServices.ShutdownRequested)
                {
                    await _journal.CloseSessionAsync(name, newSession, now).ConfigureAwait(false);
                    _identity = _identity with { SessionId = "" };
                    return;
                }
            }
            catch
            {
                _identity = previousIdentity;
                throw;
            }

            // Never block the owner of the gate on the dispatcher: shutdown closes
            // the session from the dispatcher thread, which would deadlock here.
            UiDispatch.BeginInvoke(() =>
            {
                var selected = _viewModel.Characters.FirstOrDefault(c =>
                    string.Equals(c.Name, name, StringComparison.Ordinal));
                _viewModel.SetActiveSilently(selected);
            });
            _hotSetRefresher();
            CharacterSwitched?.Invoke(this, new CharacterChangedEventArgs(name));
            // A completed detected switch settles the retry budget: a later, genuinely new
            // detection gets its own bounded retry rather than inheriting this one's.
            if (detected) ResetDeferredRetries();
        }
        finally
        {
            _switchGate.Release();
            TryLaunchDeferredDetectedSwitch();
        }
    }

    /// <summary>
    /// Remembers a detected change that could not take the gate, coalescing successive
    /// detections to the latest name. No retry count is consumed here; the single retry is
    /// granted (and bounded) by TryLaunchDeferredDetectedSwitch when the gate is released.
    /// </summary>
    private void DeferDetectedSwitch(string name)
    {
        lock (_deferredLock)
            _deferredDetectedName = name; // latest detection wins
        CaptureLog.WriteWarn(typeof(CharacterSessionTracker),
            $"Character switch to '{name}' deferred: switch gate busy; will retry when it is released.");
    }

    private void ResetDeferredRetries()
    {
        lock (_deferredLock)
            _deferredRetries = 0;
    }

    /// <summary>
    /// Called from the finally of every switch, just after the gate is released. Starts the
    /// deferred detected change (if any) so a later trade or loot is never stamped to the
    /// character that just left. Coalescing already happened in DeferDetectedSwitch. The
    /// retry is granted at most MaxDeferredRetries times; if that is exhausted the pending
    /// change is logged and dropped rather than retried forever.
    /// </summary>
    private void TryLaunchDeferredDetectedSwitch()
    {
        string? pending = null;
        var abandoned = false;
        var attempts = 0;
        lock (_deferredLock)
        {
            if (_deferredDetectedName is not null)
            {
                pending = _deferredDetectedName;
                _deferredDetectedName = null;
                attempts = _deferredRetries;
                if (attempts >= MaxDeferredRetries)
                {
                    _deferredRetries = 0;
                    abandoned = true;
                }
                else
                {
                    _deferredRetries++;
                    _deferredRetryLaunches++;
                }
            }
        }

        if (pending is null) return;
        if (abandoned)
        {
            CaptureLog.WriteWarn(typeof(CharacterSessionTracker),
                $"Character switch to '{pending}' abandoned after {attempts} deferred retries; identity unchanged.");
            return;
        }
        // Fire-and-forget: the gate holder must not be blocked by the retry it just started.
        _ = RunDeferredDetectedSwitchAsync(pending);
    }

    private async Task RunDeferredDetectedSwitchAsync(string name)
    {
        try { await DetectedChangeAsync(name).ConfigureAwait(false); }
        catch (Exception exception) { CaptureLog.WriteError(typeof(CharacterSessionTracker), exception); }
    }

    private async void Source_CharacterChanged(object? sender, CharacterChangedEventArgs e)
    {
        try { await DetectedChangeAsync(e.CharacterName).ConfigureAwait(false); }
        catch (Exception exception) { CaptureLog.WriteError(typeof(CharacterSessionTracker), exception); }
    }

    public void Dispose()
    {
        StopCapture();
        _switchGate.Dispose();
    }
}
