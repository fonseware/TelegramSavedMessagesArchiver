using System.Windows;
using TelegramSavedMessagesArchiver.Forms;

namespace TelegramSavedMessagesArchiver;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        WTelegram.Helpers.Log = static (_, _) => { };
        base.OnStartup(e);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }
}
