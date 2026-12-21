using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class JournalDraft : INotifyPropertyChanged
{
    private string _kind = "manual";
    private string _itemId = "";
    private double _quantity = 1;
    private double _realized;
    private double _projected;
    private string _notes = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Kind { get => _kind; set => Set(ref _kind, value); }

    public string ItemId { get => _itemId; set => Set(ref _itemId, value); }

    public double Quantity { get => _quantity; set => Set(ref _quantity, value); }

    public double Realized { get => _realized; set => Set(ref _realized, value); }

    public double Projected { get => _projected; set => Set(ref _projected, value); }

    public string Notes { get => _notes; set => Set(ref _notes, value); }

    public void CopyFrom(JournalDetail entry)
    {
        Kind = entry.Kind;
        ItemId = entry.ItemId;
        Quantity = entry.Quantity;
        Realized = entry.RealizedSilver;
        Projected = entry.ProjectedSilver;
        Notes = entry.Notes;
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class JournalViewModel : INotifyPropertyChanged, IActivatable, IDisposable
{
    private bool _activated;
    private int _visiblePages = 1;
    private bool _hasMore;
    private JournalPeriod _period = JournalPeriod.All;
    private string _character = "All characters";
    private string _status = "Journal entries across characters and periods.";
    private bool _statusIsError;
    private bool _isBusy;
    private string _csvPath = "journal-export.csv";
    private JournalDetail? _selectedRow;
    private JournalSummary _summary = new(0, 0, 0, "", 0);
    private CancellationTokenSource? _operationCts;
    private Profile.CharacterSessionTracker? _subscribedSessions;
    private int _operationRunning;
    private int _refreshGeneration;
    private bool _isInitialLoadPending;
    private bool _showEmptyState;

    /// <summary>Bounded retries for the first grid read: the journal store can still be
    /// opening when the Journal tab is first activated.</summary>
    internal const int InitialLoadMaxAttempts = 3;

    /// <summary>Delay between initial-load retries, scaled by the failed attempt number.</summary>
    internal static readonly TimeSpan InitialLoadRetryDelay = TimeSpan.FromMilliseconds(200);

    public JournalViewModel()
    {
        Characters.Add("All characters");
        foreach (var character in AppServices.ProfileState.Characters) Characters.Add(character.Name);
        if (AppServices.ProfileState.Characters is INotifyCollectionChanged live)
            live.CollectionChanged += Characters_CollectionChanged;
        // Filter() resolves the active session once per refresh. Without this subscription
        // the grid kept the previous session until a manual Refresh, unlike Transport,
        // Island and Craft which all follow CharacterSwitched.
        _subscribedSessions = AppServices.Sessions;
        if (_subscribedSessions is { } sessions)
            sessions.CharacterSwitched += Sessions_CharacterSwitched;
        Periods = Enum.GetValues<JournalPeriod>();
        RefreshCommand = new RelayCommand(() => { _visiblePages = 1; Refresh(); });
        LoadMoreCommand = new RelayCommand(() => { _visiblePages++; Refresh(); }, _ => HasMore);
        AddCommand = new RelayCommand(AddAsync, ex =>
        {
            IsBusy = false;
            ActiveOperation = null;
            SetStatusError($"Add failed: {ex.Message}");
        });
        EditCommand = new RelayCommand(EditAsync, _ => SelectedRow is not null);
        DeleteCommand = new RelayCommand(DeleteAsync, _ => SelectedRow is not null);
        ExportCommand = new RelayCommand(ExportAsync, ex => SetStatusError($"Export failed: {ex.Message}"));
        ImportCommand = new RelayCommand(ImportAsync, ex => SetStatusError($"Import failed: {ex.Message}"));
        CancelCommand = new RelayCommand(Cancel, _ => IsBusy);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public void Activate()
    {
        if (_activated) return;
        _activated = true;
        _ = ActivateInitialLoadAsync();
    }

    /// <summary>
    /// First grid load with bounded retries. The journal store may still be opening when
    /// the tab is first shown; the old fire-and-forget Refresh() silently dropped that
    /// failure and left the empty invitation and 0/0/0 on screen until a manual Refresh.
    /// Every failure is logged and the final one is surfaced in Status instead.
    /// </summary>
    internal async Task ActivateInitialLoadAsync(CancellationToken cancellationToken = default)
    {
        IsInitialLoadPending = true;
        ShowEmptyState = false;
        Status = "Loading journal…";
        try
        {
            for (var attempt = 1; attempt <= InitialLoadMaxAttempts; attempt++)
            {
                try
                {
                    await RefreshAsync(cancellationToken).ConfigureAwait(true);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    CaptureLog.WriteError(typeof(JournalViewModel), exception);
                    if (attempt == InitialLoadMaxAttempts)
                    {
                        SetStatusError($"Could not load journal entries - {exception.Message}. Press Refresh to try again.");
                        return;
                    }
                    try
                    {
                        await Task.Delay(InitialLoadRetryDelay * attempt, cancellationToken).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                }
            }
        }
        finally
        {
            IsInitialLoadPending = false;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Array Periods { get; }

    public ObservableCollection<string> Characters { get; } = [];

    public ResettableCollection<JournalDetail> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public const int PageSize = 500;

    /// <summary>Entries fetched so far: PageSize × pages loaded.</summary>
    public int VisibleLimit => PageSize * _visiblePages;

    public bool HasMore
    {
        get => _hasMore;
        private set { if (_hasMore == value) return; _hasMore = value; OnPropertyChanged(); }
    }

    public ICommand RefreshCommand { get; }

    public ICommand LoadMoreCommand { get; }

    public ICommand AddCommand { get; }

    public ICommand EditCommand { get; }

    public ICommand DeleteCommand { get; }

    public ICommand ExportCommand { get; }

    public ICommand ImportCommand { get; }

    /// <summary>Cancels the journal read/write currently in progress (typically a large import).</summary>
    public ICommand CancelCommand { get; }

    /// <summary>True while an add/edit/delete/export/import is awaiting the store.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    /// <summary>The in-flight import/export/long-running task, or null when idle.</summary>
    public Task? ActiveOperation { get; private set; }

    /// <summary>
    /// Cancels the in-flight operation and awaits it (at most five seconds) so shutdown
    /// can checkpoint the store after all writes have stopped. Cancellation is expected
    /// here and never reported as an exit failure.
    /// </summary>
    public async Task CancelActiveOperationAsync()
    {
        var cts = _operationCts;
        var operation = ActiveOperation;
        if (cts is null && operation is null) return;
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { } // the operation finished between the read and Cancel
        if (operation is null) return;
        try
        {
            var finished = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(5)))
                .ConfigureAwait(false);
            if (finished == operation)
                await operation.ConfigureAwait(false);
            else if (AppServices.JournalService.PendingRollback is { } rollback)
                await rollback.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Shutdown must continue past a cancelled or faulted import.
        }
    }

    public JournalDraft Draft { get; } = new();

    public JournalPeriod Period
    {
        get => _period;
        set { _period = value; OnPropertyChanged(); Refresh(); }
    }

    public string Character
    {
        get => _character;
        set { _character = value; OnPropertyChanged(); Refresh(); }
    }

    public string CsvPath { get => _csvPath; set => SetProperty(ref _csvPath, value); }

    public string Status
    {
        get => _status;
        set
        {
            SetProperty(ref _status, value);
            StatusIsError = false;
        }
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public void SetStatusError(string message)
    {
        Status = message;
        StatusIsError = true;
    }

    public JournalSummary Summary { get => _summary; set => SetProperty(ref _summary, value); }

    /// <summary>True only during the first, retried load of the journal grid.</summary>
    public bool IsInitialLoadPending
    {
        get => _isInitialLoadPending;
        private set => SetProperty(ref _isInitialLoadPending, value);
    }

    /// <summary>
    /// True only after a successful load that genuinely returned no rows. The grid's
    /// "no entries" invitation must stay hidden while the first load is pending or failed.
    /// </summary>
    public bool ShowEmptyState
    {
        get => _showEmptyState;
        private set => SetProperty(ref _showEmptyState, value);
    }

    public JournalDetail? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value)) return;
            if (value is null) return;
            Draft.CopyFrom(value);
        }
    }

    private void Characters_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UiDispatch.BeginInvoke(() =>
        {
            if (e.NewItems is not null)
                foreach (CharacterProfile character in e.NewItems)
                    if (!Characters.Contains(character.Name)) Characters.Add(character.Name);
            if (e.OldItems is not null)
                foreach (CharacterProfile character in e.OldItems)
                    Characters.Remove(character.Name);
        });
    }

    private void Sessions_CharacterSwitched(object? sender, CharacterChangedEventArgs e) =>
        UiDispatch.BeginInvoke(() => { _visiblePages = 1; Refresh(); });

    public void Dispose()
    {
        if (_subscribedSessions is { } sessions)
            sessions.CharacterSwitched -= Sessions_CharacterSwitched;
        _subscribedSessions = null;
    }

    private JournalFilter Filter() => new(
        Period,
        JournalPeriods.KeyFor(Period, DateTimeOffset.UtcNow, AppServices.Sessions.CurrentSessionId),
        string.Equals(Character, "All characters", StringComparison.Ordinal) ? null : Character);

    private void Refresh() => _ = RefreshAsync();

    /// <summary>
    /// Identity of one in-flight grid query: the generation that started it and the
    /// row limit it actually queried. A newer refresh supersedes older generations,
    /// and HasMore must be derived from this query's limit, not the limit current
    /// when the result finally gets applied.
    /// </summary>
    internal readonly record struct JournalRefreshQuery(int Generation, int Limit)
    {
        internal bool HasMore(int rowCount) => rowCount >= Limit;
    }

    /// <summary>Registers a new grid query, superseding any older one still in flight.</summary>
    internal JournalRefreshQuery BeginRefresh(int limit) =>
        new(Interlocked.Increment(ref _refreshGeneration), limit);

    /// <summary>True only while the query is still the newest and has not been cancelled.</summary>
    internal bool IsCurrentRefresh(JournalRefreshQuery query, CancellationToken cancellationToken) =>
        query.Generation == Volatile.Read(ref _refreshGeneration) && !cancellationToken.IsCancellationRequested;

    /// <summary>Paged rows plus the full-range KPIs; extracted so the wiring is testable.</summary>
    internal static async Task<(IReadOnlyList<JournalDetail> Rows, JournalSummary Summary)> LoadPageAsync(
        JournalService service, JournalFilter filter, int limit, CancellationToken cancellationToken = default)
    {
        var rows = await service.QueryAsync(filter, cancellationToken, limit).ConfigureAwait(false);
        var summary = await service.SummaryAsync(filter, cancellationToken).ConfigureAwait(false);
        return (rows, summary);
    }

    private async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var query = BeginRefresh(VisibleLimit);
        var filter = Filter();
        var period = Period;
        var character = Character;
        // KPIs must cover every entry, not just the currently loaded page. Run the
        // whole read off the dispatcher: with synchronous SQLite reads the row loop
        // used to materialize 100k JournalDetail rows on the UI thread (~1.25 s on
        // first open, 0.3–1.05 s on later refreshes). Only the batched grid fill
        // below runs back on the UI thread. Paging, filters and the KPI summary are
        // unchanged.
        var (rows, summary) = await Task.Run(
                () => LoadPageAsync(AppServices.JournalService, filter, query.Limit, cancellationToken),
                cancellationToken)
            .ConfigureAwait(true);
        if (!IsCurrentRefresh(query, cancellationToken)) return;
        // Before: one Rows.ResetWith of all 500 rows in a single dispatcher turn
        // blocked the first Journal open 303–353 ms. After: clear once, then fill in
        // 100-row batches yielding the dispatcher between them. All rows, the summary
        // and paging stay identical.
        await GridRowChunker.ApplyAsync(
                Rows, rows, GridRowChunker.YieldToDispatcherAsync,
                () => IsCurrentRefresh(query, cancellationToken), cancellationToken)
            .ConfigureAwait(true);
        // Check again at apply time: a newer refresh may have started while this
        // result was waiting through the batched fill.
        if (!IsCurrentRefresh(query, cancellationToken)) return;
        RowsView.Refresh();
        HasMore = query.HasMore(rows.Count);
        Summary = summary;
        ShowEmptyState = Rows.Count == 0;
        Status = $"{Rows.Count} entries · {period} · {character}";
    }

    /// <summary>
    /// Runs one journal operation off the dispatcher with a progress status and a token
    /// the Cancel command can fire. Only one operation may be in flight, matching the
    /// serial behaviour the old blocking calls had.
    /// </summary>
    private Task RunAsync(string progress, Func<CancellationToken, Task> work)
    {
        if (Interlocked.Exchange(ref _operationRunning, 1) != 0) return Task.CompletedTask;
        var cts = new CancellationTokenSource();
        _operationCts = cts;
        // Publish the task before work can start: even a synchronously completing
        // operation must have a non-null ActiveOperation for its whole lifetime.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ActiveOperation = completion.Task;
        IsBusy = true;
        Status = progress;
        CommandManager.InvalidateRequerySuggested();
        _ = RunCoreAsync(cts, work, completion);
        return completion.Task;
    }

    private async Task RunCoreAsync(CancellationTokenSource cts, Func<CancellationToken, Task> work,
        TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            await work(cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested) Status = "Operation cancelled.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Status = "Operation cancelled.";
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            _operationCts = null;
            ActiveOperation = null;
            IsBusy = false;
            cts.Dispose();
            Volatile.Write(ref _operationRunning, 0);
            CommandManager.InvalidateRequerySuggested();
            // Complete only after the idle state is visible to the shutdown waiter.
            if (failure is null) completion.TrySetResult();
            else completion.TrySetException(failure);
        }
    }

    private void Cancel()
    {
        var cts = _operationCts;
        if (cts is null) return;
        Status = "Cancelling…";
        cts.Cancel();
    }

    private Task AddAsync()
    {
        if (string.IsNullOrWhiteSpace(Draft.ItemId)) return Task.CompletedTask;
        // The store rejects an empty session id; fail with a visible status instead of
        // leaving RelayCommand to log it while the UI stays stuck on "Adding entry…".
        if (string.IsNullOrWhiteSpace(AppServices.Sessions?.CurrentSessionId))
        {
            SetStatusError("Add failed: no active session. Select a character first.");
            return Task.CompletedTask;
        }
        return RunAsync("Adding entry…", async token =>
        {
            await AppServices.JournalService.AddAsync(new JournalEntryInput(
                Draft.Kind, DateTimeOffset.UtcNow,
                AppServices.Sessions.CurrentCharacter, AppServices.Sessions.CurrentSessionId,
                Draft.ItemId, Draft.Quantity, Draft.Realized, Draft.Projected, Draft.Notes), token)
                .ConfigureAwait(true);
            await RefreshAsync(token).ConfigureAwait(true);
            Status = "Entry added.";
        });
    }

    private Task EditAsync()
    {
        if (SelectedRow is null) return Task.CompletedTask;
        return RunAsync("Updating entry…", async token =>
        {
            await AppServices.JournalService.UpdateAsync(SelectedRow.Id, new JournalEntryInput(
                Draft.Kind, SelectedRow.Timestamp, SelectedRow.CharacterId, SelectedRow.SessionId,
                Draft.ItemId, Draft.Quantity, Draft.Realized, Draft.Projected, Draft.Notes, SelectedRow.GroupId),
                token).ConfigureAwait(true);
            await RefreshAsync(token).ConfigureAwait(true);
            Status = "Entry updated.";
        });
    }

    private Task DeleteAsync()
    {
        if (SelectedRow is null) return Task.CompletedTask;
        var answer = MessageBox.Show(
            "Delete this entry and every row in its group? This cannot be undone.",
            "Delete journal entry", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return Task.CompletedTask;
        return RunAsync("Deleting entry…", async token =>
        {
            await AppServices.JournalService.DeleteAsync(SelectedRow.GroupId, token).ConfigureAwait(true);
            await RefreshAsync(token).ConfigureAwait(true);
            Status = "Entry deleted.";
        });
    }

    private Task ExportAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = string.IsNullOrWhiteSpace(CsvPath) ? "journal-export.csv" : CsvPath,
            DefaultExt = ".csv",
            AddExtension = true,
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        CsvPath = dialog.FileName;
        return RunAsync("Exporting CSV…", async token =>
        {
            var exported = await AppServices.JournalService.ExportCsvAsync(CsvPath, Filter(), token)
                .ConfigureAwait(true);
            Status = $"Exported {exported} entries to {CsvPath}";
        });
    }

    private Task ImportAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            FileName = string.IsNullOrWhiteSpace(CsvPath) ? "" : CsvPath,
            DefaultExt = ".csv",
            CheckFileExists = true,
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        CsvPath = dialog.FileName;
        return RunAsync("Importing CSV…", async token =>
        {
            // ImportCsvResultAsync runs the write loop on a worker like export, so the
            // dispatcher stays free and Cancel remains clickable for a large journal.
            var result = await AppServices.JournalService.ImportCsvResultAsync(CsvPath, token)
                .ConfigureAwait(true);
            await RefreshAsync(token).ConfigureAwait(true);
            Status = result.Skipped == 0
                ? $"Imported {result.Imported} entries from {CsvPath}"
                : $"Imported {result.Imported} entries from {CsvPath}; skipped {result.Skipped} invalid rows";
        });
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Fills a grid collection in bounded batches, yielding the dispatcher between them
/// so the UI can paint. The target is cleared once and refilled in source order, so the
/// final contents are identical to a single ResetWith. Shared by the three first-activation
/// grid view models (journal, storage history and loot).
///
/// Timing notes: before chunking, the first grid open blocked the dispatcher for
/// 303–440 ms in a single ResetWith; after, at most BatchSize rows are applied per turn.
///
/// Finding 22: the remaining first-activation gap is the first DataGrid measure/arrange
/// once rows exist, not the grid fill. The 100-row adds cost 1-3 ms and later yields
/// 1-2 ms, but the first yield cost 282-347 ms in the app. A standalone WPF harness
/// with this exact column set reproduced 368-441 ms on that first layout. Median of
/// five fresh-process runs: baseline 441 ms; recycling only 395 ms; fixed row/header
/// heights 377 ms; recycling plus fixed heights 293 ms (kept in JournalView.xaml);
/// recycling, heights and a fixed Notes width 284 ms. The extra 9 ms from a fixed
/// Notes width changed column stretching, so it was dropped. Pre-warming an empty
/// grid (376 ms) and pre-realising a single row (366 ms) were inside the noise band.
/// No row, column, sort, selection or paging feature was removed.
/// </summary>
internal static class GridRowChunker
{
    /// <summary>Rows applied per dispatcher turn (one fifth of the 500-row grid page).</summary>
    internal const int BatchSize = 100;

    /// <summary>
    /// Clears <paramref name="target"/> once and appends <paramref name="source"/> in
    /// batches. <paramref name="betweenBatches"/> receives the cumulative row count
    /// after each batch and must hand control back to the UI thread; tests use it to
    /// observe the batch boundaries. A result superseded mid-fill stops early - the
    /// newer refresh will reset the grid again.
    /// </summary>
    internal static async Task ApplyAsync<T>(
        ObservableCollection<T> target,
        IReadOnlyList<T> source,
        Func<int, Task> betweenBatches,
        Func<bool> isCurrent,
        CancellationToken cancellationToken = default)
    {
        target.Clear();
        for (var offset = 0; offset < source.Count; offset += BatchSize)
        {
            if (!isCurrent() || cancellationToken.IsCancellationRequested) return;
            var end = Math.Min(offset + BatchSize, source.Count);
            for (var i = offset; i < end; i++) target.Add(source[i]);
            // Task.Yield captures the current SynchronizationContext (the WPF
            // dispatcher), so queued input and rendering run before the next batch.
            await betweenBatches(target.Count).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Production hand-off: yield to the dispatcher between batches. With no WPF
    /// application (unit tests) there is nothing to paint, so complete inline and
    /// keep the fill deterministic - the same headless rule UiDispatch uses.
    /// </summary>
    internal static Task YieldToDispatcherAsync(int _) =>
        Application.Current is null ? Task.CompletedTask : YieldCoreAsync();

    private static async Task YieldCoreAsync() => await Task.Yield();
}
