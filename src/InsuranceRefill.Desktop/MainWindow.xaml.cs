using InsuranceRefill.Core;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.Windows;

namespace InsuranceRefill.Desktop;

public partial class MainWindow : Window
{
    private readonly ExcelImportService _excel = new();
    private readonly MasterWorkbookReader _masterReader = new();
    private readonly ObservableCollection<object> _preview = new();
    private Database? _database;
    private MasterManagerService? _masterManager;
    private IReadOnlyList<MasterCode>? _pendingMaster;
    private string? _pendingMasterPath;

    public MainWindow()
    {
        InitializeComponent();
        PreviewGrid.ItemsSource = _preview;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var dataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InsuranceRefill");
            var dbPath = Path.Combine(dataFolder, "insurance-refill.db");
            _database = new Database(dbPath);
            await _database.InitializeAsync();
            _masterManager = new MasterManagerService(_database);
            var current = await _masterManager.GetCurrentAsync();
            MasterSummaryText.Text = current.Count == 0
                ? "No Master is stored yet. Initial Master setup is required."
                : $"Stored Master: {current.Count:N0} codes.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Database initialization failed: {ex.Message}";
        }
    }

    private async void SelectMaster_Click(object sender, RoutedEventArgs e)
    {
        if (_masterManager is null) return;
        var dialog = new OpenFileDialog
        {
            Filter = "Excel Workbook (*.xlsx;*.xlsm)|*.xlsx;*.xlsm",
            Multiselect = false,
            Title = "Select the new Master workbook"
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            StatusText.Text = "Reading Master column A and comparing codes...";
            var incoming = _masterReader.Read(dialog.FileName);
            var diff = await _masterManager.CompareAsync(incoming);
            _pendingMaster = incoming;
            _pendingMasterPath = dialog.FileName;
            MasterPathText.Text = $"Master: {dialog.FileName}";
            MasterSummaryText.Text =
                $"Added: {diff.AddedCount:N0} | Removed: {diff.RemovedCount:N0} | " +
                $"Unchanged: {diff.UnchangedCount:N0} | New total: {incoming.Count:N0}";
            _preview.Clear();
            foreach (var item in diff.Added.Take(1000))
                _preview.Add(new { Change = "ADDED", item.Code });
            foreach (var item in diff.Removed.Take(1000))
                _preview.Add(new { Change = "REMOVED", item.Code });
            if (_preview.Count == 0)
                _preview.Add(new { Change = "NO CHANGES", Code = "The uploaded Master matches the stored codes." });
            CommitMasterButton.IsEnabled = true;
            StatusText.Text = $"Comparison ready. Preview shows up to 1,000 Added and 1,000 Removed codes. No database changes have been made.";
        }
        catch (Exception ex)
        {
            _pendingMaster = null;
            _pendingMasterPath = null;
            CommitMasterButton.IsEnabled = false;
            StatusText.Text = $"Master read/compare failed: {ex.Message}";
        }
    }

    private async void CommitMaster_Click(object sender, RoutedEventArgs e)
    {
        if (_masterManager is null || _pendingMaster is null || _pendingMasterPath is null) return;
        var answer = MessageBox.Show(
            "Replace the stored Master code list with this file?\n\nHistorical purchase rows will NOT be deleted.",
            "Confirm Master update", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            CommitMasterButton.IsEnabled = false;
            var result = await _masterManager.CommitAsync(_pendingMaster, _pendingMasterPath);
            MasterSummaryText.Text =
                $"Master updated: {result.TotalCodes:N0} codes | Added: {result.Added:N0} | Removed: {result.Removed:N0}";
            StatusText.Text = $"Master refresh committed at {result.RefreshedAt.LocalDateTime:g}. Historical sales were preserved.";
            _pendingMaster = null;
            _pendingMasterPath = null;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Master update failed; transaction was rolled back: {ex.Message}";
            CommitMasterButton.IsEnabled = true;
        }
    }

    private void SelectQ1_Click(object sender, RoutedEventArgs e) => SelectSalesWorkbook(true);
    private void SelectQ2_Click(object sender, RoutedEventArgs e) => SelectSalesWorkbook(false);

    private void SelectSalesWorkbook(bool isQ1)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Excel Workbook (*.xlsx;*.xlsm)|*.xlsx;*.xlsm",
            Multiselect = false,
            Title = isQ1 ? "Select Q1" : "Select Q2"
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var result = _excel.ReadWorkbook(dialog.FileName);
            if (isQ1) Q1PathText.Text = $"Q1: {dialog.FileName}";
            else Q2PathText.Text = $"Q2: {dialog.FileName}";

            _preview.Clear();
            foreach (var row in result.Rows.Take(100))
                _preview.Add(new
                {
                    row.SourceFile, row.ReceiptNumber, row.TrxDate, row.TrxTime,
                    row.MembershipId, row.ItemCode, row.Description, row.Quantity
                });
            StatusText.Text =
                $"{Path.GetFileName(dialog.FileName)} | Sheet: {result.WorksheetName} | " +
                $"Data rows: {result.DataRowCount} | Parsed rows: {result.Rows.Count} | Warnings: {result.Warnings.Count}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Sales workbook read failed: {ex.Message}";
        }
    }
}
