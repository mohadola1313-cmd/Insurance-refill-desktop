using InsuranceRefill.Core;
using Microsoft.Win32;
using System.Collections.ObjectModel;

namespace InsuranceRefill.Desktop;

public partial class MainWindow : System.Windows.Window
{
    private readonly ExcelImportService _excel = new();
    private string? _q1Path;
    private string? _q2Path;
    private readonly ObservableCollection<PreviewRow> _preview = new();

    public MainWindow()
    {
        InitializeComponent();
        PreviewGrid.ItemsSource = _preview;
    }

    private void SelectQ1_Click(object sender, RoutedEventArgs e)
        => SelectWorkbook(isQ1: true);

    private void SelectQ2_Click(object sender, RoutedEventArgs e)
        => SelectWorkbook(isQ1: false);

    private void SelectWorkbook(bool isQ1)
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

            if (isQ1)
            {
                _q1Path = dialog.FileName;
                Q1PathText.Text = $"Q1: {dialog.FileName}";
            }
            else
            {
                _q2Path = dialog.FileName;
                Q2PathText.Text = $"Q2: {dialog.FileName}";
            }

            _preview.Clear();
            foreach (var row in result.Rows.Take(100))
            {
                _preview.Add(new PreviewRow(
                    row.SourceFile, row.ReceiptNumber, row.TrxDate, row.TrxTime,
                    row.MembershipId, row.ItemCode, row.Description, row.Quantity));
            }

            StatusText.Text =
                $"{Path.GetFileName(dialog.FileName)} | Sheet: {result.WorksheetName} | " +
                $"Data rows: {result.DataRowCount} | Parsed rows: {result.Rows.Count} | " +
                $"Warnings: {result.Warnings.Count}. " +
                "Master validation is the next pipeline stage.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Import error: {ex.Message}";
        }
    }

    private sealed record PreviewRow(
        string SourceFile,
        string ReceiptNumber,
        string TrxDate,
        string TrxTime,
        string MembershipId,
        string Code,
        string Description,
        decimal Quantity);
}
