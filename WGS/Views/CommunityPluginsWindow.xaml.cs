using System.Windows;
using System.Windows.Input;
using WGS.ViewModels;

namespace WGS.Views;

public partial class CommunityPluginsWindow : Window
{
    public CommunityPluginsWindow(CommunityPluginsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Confirm = text => System.Windows.MessageBox.Show(this, text, "Community plugins",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        Loaded += async (_, _) => await vm.LoadAsync();
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
