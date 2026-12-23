using LeadStoreAutoBot.ViewModels;
using Wpf.Ui.Controls;

namespace LeadStoreAutoBot;

public partial class MainWindow : FluentWindow
{
    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = $"v{Services.UpdateService.CurrentVersion.ToString(3)}";
        DataContext = new MainViewModel();
    }
}
