using System.IO;
using System.Text;
using System.Windows;
using PmxStudio.App.Windows;

namespace PmxStudio.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show($"发生未处理的界面异常:\n{args.Exception.Message}", "PmxStudio", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        string? initialFile = e.Args.FirstOrDefault(a => File.Exists(a));
        var win = new MainWindow(initialFile);
        MainWindow = win;
        win.Show();
    }
}
