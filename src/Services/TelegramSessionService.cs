using System.Security.Cryptography;
using System.Text;
using TL;

namespace TelegramSavedMessagesArchiver.Services;

public sealed class TelegramSessionService : IAsyncDisposable
{
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private WTelegram.Client? _client;
    private TelegramCredentials? _credentials;
    private string? _sessionPath;

    public string? NextLoginStep { get; private set; }
    public bool IsAuthenticated => _client?.User is not null;
    public string AccountName
    {
        get
        {
            var user = _client?.User;
            if (user is null)
                return "Not connected";

            var name = string.Join(" ", new[] { user.first_name, user.last_name }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            return string.IsNullOrWhiteSpace(name) ? user.username ?? $"Telegram user {user.id}" : name;
        }
    }

    public async Task<string?> BeginLoginAsync(TelegramCredentials credentials, string phoneNumber)
    {
        if (credentials.ApiId <= 0 || string.IsNullOrWhiteSpace(credentials.ApiHash))
            throw new ArgumentException("Enter a valid Telegram API ID and API hash.");
        if (string.IsNullOrWhiteSpace(phoneNumber))
            throw new ArgumentException("Enter the phone number for the Telegram account.");

        await _loginLock.WaitAsync();
        try
        {
            if (_client is not null)
            {
                await _client.DisposeAsync();
                _client = null;
            }

            _credentials = credentials;
            _sessionPath = GetSessionPath(phoneNumber);
            var sessionFolder = Path.GetDirectoryName(_sessionPath)!;
            Directory.CreateDirectory(sessionFolder);

            _client = new WTelegram.Client(GetConfigValue)
            {
                FloodRetryThreshold = 60
            };

            NextLoginStep = await _client.Login(phoneNumber);
            return NextLoginStep;
        }
        catch
        {
            await DisposeClientAsync();
            throw;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    public async Task<string?> ContinueLoginAsync(string answer)
    {
        await _loginLock.WaitAsync();
        try
        {
            if (_client is null || string.IsNullOrWhiteSpace(NextLoginStep))
                throw new InvalidOperationException("Start Telegram sign-in before entering a verification answer.");

            NextLoginStep = await _client.Login(answer);
            return NextLoginStep;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    public WTelegram.Client GetAuthenticatedClient()
    {
        if (_client?.User is null)
            throw new InvalidOperationException("Connect a Telegram account before starting an archive.");
        return _client;
    }

    public async Task ForceDisconnectAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        NextLoginStep = null;
        if (client is not null)
            await client.DisposeAsync();
    }

    private string? GetConfigValue(string key) => key switch
    {
        "api_id" when _credentials is not null => _credentials.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "api_hash" => _credentials?.ApiHash,
        "session_pathname" => _sessionPath,
        _ => null
    };

    private static string GetSessionPath(string phoneNumber)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(phoneNumber.Trim()));
        var accountKey = Convert.ToHexString(bytes.AsSpan(0, 12));
        CryptographicOperations.ZeroMemory(bytes);
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TelegramSavedMessagesArchiver",
            "sessions",
            $"account-{accountKey}.session");
    }

    private async Task DisposeClientAsync()
    {
        if (_client is null)
            return;

        await _client.DisposeAsync();
        _client = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _loginLock.WaitAsync();
        try
        {
            await DisposeClientAsync();
        }
        finally
        {
            _loginLock.Release();
            _loginLock.Dispose();
        }
    }
}
