namespace TelegramSavedMessagesArchiver;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WTelegram.Helpers.Log = static (_, _) => { };
        ApplicationConfiguration.Initialize();
        Application.Run(new Forms.MainForm());
    }
}
