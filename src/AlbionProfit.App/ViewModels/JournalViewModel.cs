using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Common;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class JournalDraft
{
    public string Kind { get; set; } = "manual";

    public string ItemId { get; set; } = "";

    public double Quantity { get; set; } = 1;

    public double Realized { get; set; }

    public double Projected { get; set; }

    public string Notes { get; set; } = "";
}

public sealed class JournalViewModel : INotifyPropertyChanged
{
    private JournalPeriod _period = JournalPeriod.All;
    private string _character = "All characters";
    private string _status = "Journal entries across characters and periods.";
    private string _csvPath = "journal-export.csv";
    private JournalDetail? _selectedRow;
    private JournalSummary _summary = new(0, 0, 0, "", 0);

    public JournalViewModel()
    {
        Characters.Add("All characters");
        foreach (var character in AppServices.ProfileState.Characters) Characters.Add(character.Name);
        Periods = Enum.GetValues<JournalPeriod>();
        RefreshCommand = new RelayCommand(Refresh);
        AddCommand = new RelayCommand(Add);
        EditCommand = new RelayCommand(Edit, _ => SelectedRow is not null);
        DeleteCommand = new RelayCommand(Delete, _ => SelectedRow is not null);
        ExportCommand = new RelayCommand(Export);
        ImportCommand = new RelayCommand(Import);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Array Periods { get; }

    public ObservableCollection<string> Characters { get; } = [];

    public ObservableCollection<JournalDetail> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand RefreshCommand { get; }

    public ICommand AddCommand { get; }

    public ICommand EditCommand { get; }

    public ICommand DeleteCommand { get; }

    public ICommand ExportCommand { get; }

    public ICommand ImportCommand { get; }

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

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    public JournalSummary Summary { get => _summary; set => SetProperty(ref _summary, value); }

    public JournalDetail? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value)) return;
            if (value is null) return;
            Draft.Kind = value.Kind;
            Draft.ItemId = value.ItemId;
            Draft.Quantity = value.Quantity;
            Draft.Realized = value.RealizedSilver;
            Draft.Projected = value.ProjectedSilver;
            Draft.Notes = value.Notes;
        }
    }

    private JournalFilter Filter() => new(
        Period,
        Period == JournalPeriod.Session ? AppServices.Sessions.CurrentSessionId : null,
        string.Equals(Character, "All characters", StringComparison.Ordinal) ? null : Character);

    private void Refresh()
    {
        var filter = Filter();
        var rows = AppServices.JournalService.QueryAsync(filter).GetAwaiter().GetResult();
        Rows.Clear();
        foreach (var row in rows) Rows.Add(row);
        RowsView.Refresh();
        Summary = AppServices.JournalService.SummaryAsync(filter).GetAwaiter().GetResult();
        Status = $"{Rows.Count} entries · {Period} · {Character}";
    }

    private void Add()
    {
        if (string.IsNullOrWhiteSpace(Draft.ItemId)) return;
        AppServices.JournalService.AddAsync(new JournalEntryInput(
            Draft.Kind, DateTimeOffset.UtcNow,
            AppServices.Sessions.CurrentCharacter, AppServices.Sessions.CurrentSessionId,
            Draft.ItemId, Draft.Quantity, Draft.Realized, Draft.Projected, Draft.Notes))
            .GetAwaiter().GetResult();
        Refresh();
    }

    private void Edit()
    {
        if (SelectedRow is null) return;
        AppServices.JournalService.UpdateAsync(SelectedRow.Id, new JournalEntryInput(
            Draft.Kind, SelectedRow.Timestamp, SelectedRow.CharacterId, SelectedRow.SessionId,
            Draft.ItemId, Draft.Quantity, Draft.Realized, Draft.Projected, Draft.Notes, SelectedRow.GroupId))
            .GetAwaiter().GetResult();
        Refresh();
    }

    private void Delete()
    {
        if (SelectedRow is null) return;
        AppServices.JournalService.DeleteAsync(SelectedRow.GroupId).GetAwaiter().GetResult();
        Refresh();
    }

    private void Export()
    {
        AppServices.JournalService.ExportCsvAsync(CsvPath, Filter()).GetAwaiter().GetResult();
        Status = $"Exported {Rows.Count} entries to {CsvPath}";
    }

    private void Import()
    {
        var count = AppServices.JournalService.ImportCsvAsync(CsvPath).GetAwaiter().GetResult();
        Refresh();
        Status = $"Imported {count} entries from {CsvPath}";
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
