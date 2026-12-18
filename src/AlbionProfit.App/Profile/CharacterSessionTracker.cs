using AlbionProfit.App.Journal;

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
    private readonly JournalStore _journal;
    private readonly Action _hotSetRefresher;
    private ICharacterChangeSource? _source;
    private string _character = "";
    private string _sessionId = "";
    private bool _captureActive;

    public CharacterSessionTracker(
        ProfileStore profiles,
        ProfileViewModel viewModel,
        JournalStore journal,
        Action hotSetRefresher)
    {
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _hotSetRefresher = hotSetRefresher ?? throw new ArgumentNullException(nameof(hotSetRefresher));
    }

    public string CurrentCharacter => _character;

    public string CurrentSessionId => _sessionId;

    public bool IsCaptureActive => _captureActive;

    public event EventHandler<CharacterChangedEventArgs>? CharacterSwitched;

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
    public Task DetectedChangeAsync(string name)
    {
        _captureActive = true;
        return SwitchAsync(name, detected: true);
    }

    public void DetectedChange(string name) => _ = DetectedChangeAsync(name);

    /// <summary>Closes the current session for a graceful shutdown; no further entries are stamped.</summary>
    public async Task CloseActiveSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_sessionId.Length == 0) return;
        var character = _character;
        var session = _sessionId;
        await _journal.CloseSessionAsync(character, session, DateTimeOffset.UtcNow, cancellationToken)
            .ConfigureAwait(true);
        _sessionId = "";
    }

    /// <summary>Stamps any trade, loot or storage event with the active character and session.</summary>
    public EventStamp Stamp(string eventKind) =>
        new(_character, _sessionId, eventKind, DateTimeOffset.UtcNow);

    private async Task SwitchAsync(string name, bool detected)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (string.Equals(name, _character, StringComparison.Ordinal) && _sessionId.Length > 0) return;

        var now = DateTimeOffset.UtcNow;
        if (_sessionId.Length > 0)
            await _journal.CloseSessionAsync(_character, _sessionId, now).ConfigureAwait(true);

        _sessionId = $"{name}|{now:O}|{Guid.NewGuid():N}";
        _character = name;
        await _journal.StartSessionAsync(name, _sessionId, now).ConfigureAwait(true);
        await _profiles.SetActiveAsync(name).ConfigureAwait(true);

        var selected = _viewModel.Characters.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
        _viewModel.SetActiveSilently(selected);

        _hotSetRefresher();
        CharacterSwitched?.Invoke(this, new CharacterChangedEventArgs(name));
    }

    private async void Source_CharacterChanged(object? sender, CharacterChangedEventArgs e) =>
        await DetectedChangeAsync(e.CharacterName).ConfigureAwait(true);

    public void Dispose()
    {
        if (_source is not null) _source.CharacterChanged -= Source_CharacterChanged;
    }
}
