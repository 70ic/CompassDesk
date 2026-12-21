using System.Windows;
using System.Windows.Input;
using CompassDesk.App.ViewModels;

namespace CompassDesk.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void MainWindow_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            QuickSearchBox.Focus();
            QuickSearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void QuickSearchBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.QuickSearchSubmitCommand.Execute(null);
            e.Handled = true;
        }
    }
}
