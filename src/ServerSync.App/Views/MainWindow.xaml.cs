using System.Windows.Controls;
using ServerSync.App.ViewModels;

namespace ServerSync.App.Views;

public partial class MainWindow : System.Windows.Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainViewModel vm) : this()
    {
        DataContext = vm;
    }
}
