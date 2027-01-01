using System.Text.Json;
using TelegramSavedMessagesArchiver.Models;

namespace TelegramSavedMessagesArchiver.Services;

public sealed class UserPreferencesStore
{
    private readonly string _path = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TelegramSavedMessagesArchiver",
        "settings.json");

    public UserPreferences Load()
    {
        try
        {
            if (!File.Exists(_path))
                return new UserPreferences();

            return JsonSerializer.Deserialize<UserPreferences>(File.ReadAllText(_path)) ?? new UserPreferences();
        }
        catch (IOException)
        {
            return new UserPreferences();
        }
        catch (JsonException)
        {
            return new UserPreferences();
        }
        catch (UnauthorizedAccessException)
        {
            return new UserPreferences();
        }
    }

    public void Save(UserPreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(preferences, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporaryPath, _path, overwrite: true);
    }
}
