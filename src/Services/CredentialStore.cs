using System.Security.Cryptography;
using System.Text.Json;

namespace TelegramSavedMessagesArchiver.Services;

public sealed record TelegramCredentials(int ApiId, string ApiHash)
{
    public string? PhoneNumber { get; init; }
}

public sealed class CredentialStore
{
    private static readonly byte[] Entropy = "TelegramSavedMessagesArchiver.Credentials.v1"u8.ToArray();
    private readonly string _path;

    public CredentialStore()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TelegramSavedMessagesArchiver");
        Directory.CreateDirectory(folder);
        _path = Path.Combine(folder, "credentials.dpapi");
    }

    public TelegramCredentials? Load()
    {
        if (!File.Exists(_path))
            return null;

        var protectedBytes = File.ReadAllBytes(_path);
        var clearBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<TelegramCredentials>(clearBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clearBytes);
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    public void Save(TelegramCredentials credentials)
    {
        var clearBytes = JsonSerializer.SerializeToUtf8Bytes(credentials);
        try
        {
            var protectedBytes = ProtectedData.Protect(clearBytes, Entropy, DataProtectionScope.CurrentUser);
            var temporaryPath = _path + ".tmp";
            File.WriteAllBytes(temporaryPath, protectedBytes);
            File.Move(temporaryPath, _path, overwrite: true);
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clearBytes);
        }
    }
}
