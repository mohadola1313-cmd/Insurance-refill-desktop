using System.Globalization;
using System.Windows;
using InsuranceRefill.Core;

namespace InsuranceRefill.Desktop;

public partial class RefillRulesWindow : Window
{
    private readonly RefillRuleSettingsService _service;
    private readonly string _updatedBy;

    public RefillRulesWindow(RefillRuleSettingsService service,string updatedBy)
    {
        InitializeComponent();
        _service=service;
        _updatedBy=updatedBy;
        Loaded+=async (_,_)=>await LoadRulesAsync();
    }

    private async Task LoadRulesAsync()
    {
        try
        {
            var rules=await _service.GetCurrentAsync();
            MilkThresholdBox.Text=rules.MilkQuantityThreshold.ToString(CultureInfo.InvariantCulture);
            MilkDaysBox.Text=rules.MilkThresholdDays.ToString(CultureInfo.InvariantCulture);
            MilkMultiplierBox.Text=rules.MilkMultiplier.ToString(CultureInfo.InvariantCulture);
            LowMaximumBox.Text=rules.NonMilkLowMaximum.ToString(CultureInfo.InvariantCulture);
            MidMaximumBox.Text=rules.NonMilkMidMaximum.ToString(CultureInfo.InvariantCulture);
            LowDaysBox.Text=rules.NonMilkLowDays.ToString(CultureInfo.InvariantCulture);
            MidDaysBox.Text=rules.NonMilkMidDays.ToString(CultureInfo.InvariantCulture);
            HighDaysBox.Text=rules.NonMilkHighDays.ToString(CultureInfo.InvariantCulture);
        }
        catch(Exception ex){StatusText.Text=ex.Message;}
    }

    private async void Save_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            decimal Number(string value,string field)=>decimal.TryParse(value,NumberStyles.Number,CultureInfo.InvariantCulture,out var n)
                ?n:throw new InvalidOperationException($"Enter a valid number for {field}.");
            int Days(string value,string field)=>int.TryParse(value,NumberStyles.Integer,CultureInfo.InvariantCulture,out var n)
                ?n:throw new InvalidOperationException($"Enter a whole number for {field}.");
            var rules=new RefillRuleSettings(
                Number(MilkThresholdBox.Text,"Milk threshold"),Days(MilkDaysBox.Text,"Milk days"),
                Number(MilkMultiplierBox.Text,"Milk multiplier"),Number(LowMaximumBox.Text,"Low average threshold"),
                Number(MidMaximumBox.Text,"Medium average threshold"),Days(LowDaysBox.Text,"Low interval"),
                Days(MidDaysBox.Text,"Medium interval"),Days(HighDaysBox.Text,"High interval"));
            RefillRuleSettingsService.Validate(rules);
            await _service.SaveAsync(rules,_updatedBy);
            StatusText.Text="Rules saved locally. Use Central Reference Sync to publish them to all branches.";
            MessageBox.Show("Refill rules saved. Publish a new central reference version to distribute them.","Rules saved",MessageBoxButton.OK,MessageBoxImage.Information);
        }
        catch(Exception ex){StatusText.Text=ex.Message;}
    }

    private void Close_Click(object sender,RoutedEventArgs e)=>Close();
}
