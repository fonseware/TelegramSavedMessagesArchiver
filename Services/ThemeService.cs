using Microsoft.Win32;
using System.Windows;
using System.Windows.Media;

namespace TelegramSavedMessagesArchiver.Services;

public sealed class ThemeService : IDisposable
{
    private const string ThemeRegistryPath = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public event EventHandler? SystemThemeChanged;

    public ThemeService() => SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

    public void Apply(string mode)
    {
        var isDark = string.Equals(mode, "Dark", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(mode, "System", StringComparison.OrdinalIgnoreCase) && !IsSystemLightTheme();

        var palette = isDark
            ? new Dictionary<string, string>
            {
                ["WindowBackgroundBrush"] = "#151A21",
                ["CardBackgroundBrush"] = "#202731",
                ["BorderBrush"] = "#35404D",
                ["TextPrimaryBrush"] = "#E8EDF4",
                ["TextSecondaryBrush"] = "#BBC6D3",
                ["TextMutedBrush"] = "#94A2B2",
                ["InputBackgroundBrush"] = "#182029",
                ["InputBorderBrush"] = "#465363",
                ["SecondaryButtonBackgroundBrush"] = "#303B48",
                ["SecondaryButtonTextBrush"] = "#E3EAF2",
                ["SecondaryButtonBorderBrush"] = "#4B5868",
                ["ActivityBackgroundBrush"] = "#171E26",
                ["AccentBrush"] = "#72AEFF",
                ["ProgressTrackBrush"] = "#35404C",
                ["DisabledBackgroundBrush"] = "#3B4551",
                ["DisabledTextBrush"] = "#C0CAD5"
            }
            : new Dictionary<string, string>
            {
                ["WindowBackgroundBrush"] = "#F4F7FA",
                ["CardBackgroundBrush"] = "#FFFFFF",
                ["BorderBrush"] = "#E0E6ED",
                ["TextPrimaryBrush"] = "#273549",
                ["TextSecondaryBrush"] = "#485669",
                ["TextMutedBrush"] = "#6D7A8C",
                ["InputBackgroundBrush"] = "#FBFCFE",
                ["InputBorderBrush"] = "#D7DEE7",
                ["SecondaryButtonBackgroundBrush"] = "#F2F5F9",
                ["SecondaryButtonTextBrush"] = "#35455A",
                ["SecondaryButtonBorderBrush"] = "#D8DFE8",
                ["ActivityBackgroundBrush"] = "#FFFFFF",
                ["AccentBrush"] = "#2B78DB",
                ["ProgressTrackBrush"] = "#E6EBF1",
                ["DisabledBackgroundBrush"] = "#E6EBF1",
                ["DisabledTextBrush"] = "#526174"
            };

        foreach (var (key, value) in palette)
            Application.Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
    }

    private static bool IsSystemLightTheme()
    {
        try
        {
            return Convert.ToInt32(Registry.GetValue(ThemeRegistryPath, "AppsUseLightTheme", 1), System.Globalization.CultureInfo.InvariantCulture) != 0;
        }
        catch
        {
            return true;
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs args) => SystemThemeChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose() => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
}
