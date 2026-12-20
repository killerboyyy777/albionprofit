using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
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

public sealed class JournalViewModel : INotifyPropertyChanged, IActivatable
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
    private int _operationRunning;
    private int _refreshGeneration;

    public JournalViewModel()
    {
        Characters.Add("All characters");
        foreach (var character in AppServices.ProfileState.Characters) Characters.Add(character.Name);
        if (AppServices.ProfileState.Characters is INotifyCollectionChanged live)
            live.CollectionChanged += Characters_CollectionChanged;
        Periods = Enum.GetValues<JournalPeriod>();
        RefreshCommand = new RelayCommand(() => { _visiblePages = 1; Refresh(); });
        LoadMoreCommand = new RelayCommand(() => { _visiblePages++; Refresh(); }, _ => HasMore);
        AddCommand = new RelayCommand(AddAsync);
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
        Refresh();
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
        // KPIs must cover every entry, not just the currently loaded page.
        var (rows, summary) = await LoadPageAsync(AppServices.JournalService, filter, query.Limit, cancellationToken)
            .ConfigureAwait(true);
        if (!IsCurrentRefresh(query, cancellationToken)) return;
        UiDispatch.Invoke(() =>
        {
            // Check again at apply time: a newer refresh may have started while this
            // result was waiting for the dispatcher.
            if (!IsCurrentRefresh(query, cancellationToken)) return;
            Rows.ResetWith(rows);
            RowsView.Refresh();
            HasMore = query.HasMore(rows.Count);
            Summary = summary;
            Status = $"{Rows.Count} entries · {period} · {character}";
        });
    }

    /// <summary>
    /// Runs one journal operation off the dispatcher with a progress status and a token
    /// the Cancel command can fire. Only one operation may be in flight, matching the
    /// serial behaviour the old blocking calls had.
    /// </summary>
    private async Task RunAsync(string progress, Func<CancellationToken, Task> work)
    {
        if (Interlocked.Exchange(ref _operationRunning, 1) != 0) return;
        var cts = new CancellationTokenSource();
        _operationCts = cts;
        IsBusy = true;
        Status = progress;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            await work(cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested) Status = "Operation cancelled.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Status = "Operation cancelled.";
        }
        finally
        {
            _operationCts = null;
            IsBusy = false;
            cts.Dispose();
            Volatile.Write(ref _operationRunning, 0);
            CommandManager.InvalidateRequerySuggested();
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
            var count = await AppServices.JournalService.ImportCsvAsync(CsvPath, token).ConfigureAwait(true);
            await RefreshAsync(token).ConfigureAwait(true);
            Status = $"Imported {count} entries from {CsvPath}";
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
