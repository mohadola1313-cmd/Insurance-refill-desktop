using System.Windows;
using System.Windows.Controls;

namespace InsuranceRefill.Desktop;

public enum BranchCloudConflictChoice
{
    ReplaceCloud,
    DownloadCloud,
    Cancel
}

public sealed class BranchCloudConflictDialog : Window
{
    public BranchCloudConflictChoice Choice { get; private set; }=BranchCloudConflictChoice.Cancel;

    public BranchCloudConflictDialog(string branch,string cloudVersion,string localBaseVersion)
    {
        Title="Cloud synchronization conflict";
        Width=620;Height=330;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        ResizeMode=ResizeMode.NoResize;Background=System.Windows.Media.Brushes.White;
        var panel=new StackPanel{Margin=new Thickness(22)};
        panel.Children.Add(new TextBlock{Text="A newer cloud copy already exists.",FontSize=21,FontWeight=FontWeights.Bold,Foreground=System.Windows.Media.Brushes.Black});
        panel.Children.Add(new TextBlock{Text=$"Branch: {branch}\nCloud version: {cloudVersion}\nThis device was based on: {localBaseVersion}",Margin=new Thickness(0,12,0,18),Foreground=System.Windows.Media.Brushes.Black,TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(new TextBlock{Text="Choose exactly what should happen to the local and cloud data:",Foreground=System.Windows.Media.Brushes.Black,Margin=new Thickness(0,0,0,12)});
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var replace=new Button{Content="Replace cloud with this device",Padding=new Thickness(12,8,12,8),Margin=new Thickness(0,0,8,0)};
        var download=new Button{Content="Download cloud & cancel local sync",Padding=new Thickness(12,8,12,8),Margin=new Thickness(0,0,8,0)};
        var cancel=new Button{Content="Cancel",Padding=new Thickness(12,8,12,8)};
        replace.Click+=(_,__)=>{Choice=BranchCloudConflictChoice.ReplaceCloud;DialogResult=true;};
        download.Click+=(_,__)=>{Choice=BranchCloudConflictChoice.DownloadCloud;DialogResult=true;};
        cancel.Click+=(_,__)=>{Choice=BranchCloudConflictChoice.Cancel;DialogResult=false;};
        buttons.Children.Add(replace);buttons.Children.Add(download);buttons.Children.Add(cancel);
        panel.Children.Add(buttons);Content=panel;
    }
}
