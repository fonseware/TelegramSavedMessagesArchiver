using TelegramSavedMessagesArchiver.Data;
using TelegramSavedMessagesArchiver.Models;

namespace TelegramSavedMessagesArchiver.Services;

public sealed class ActivityLogService
{
    private ArchiveDatabase? _database;

    public event EventHandler<ActivityEntry>? EntryAdded;

    public void Attach(ArchiveDatabase database) => _database = database;
    public void Detach() => _database = null;

    public async Task WriteAsync(string level, string message, CancellationToken cancellationToken = default)
    {
        var entry = new ActivityEntry(level, message, DateTime.UtcNow);
        EntryAdded?.Invoke(this, entry);
        if (_database is not null)
            await _database.LogAsync(entry, cancellationToken);
    }
}
