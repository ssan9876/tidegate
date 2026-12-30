using System.Windows;

namespace Tidegate.Desktop;

public partial class App : Application
{
    public App() => DispatcherUnhandledException += (_, e) =>
    {
        MessageBox.Show(e.Exception.Message, "Tidegate", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    };
}
