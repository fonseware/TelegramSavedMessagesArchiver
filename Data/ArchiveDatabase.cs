using Microsoft.Data.Sqlite;
using TelegramSavedMessagesArchiver.Models;

namespace TelegramSavedMessagesArchiver.Data;

public sealed class ArchiveDatabase
{
    private readonly string _connectionString;

    public ArchiveDatabase(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Cache = SqliteCacheMode.Shared,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA foreign_keys=ON;
            CREATE TABLE IF NOT EXISTS messages (
                message_id INTEGER PRIMARY KEY,
                date_utc TEXT NOT NULL,
                text TEXT NOT NULL,
                message_type TEXT NOT NULL,
                media_category TEXT NULL,
                media_key TEXT NULL,
                original_filename TEXT NULL,
                mime_type TEXT NULL,
                media_size INTEGER NULL,
                entities_json TEXT NULL,
                unsupported_media_type TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_messages_date ON messages(date_utc);
            CREATE INDEX IF NOT EXISTS ix_messages_media ON messages(media_key);
            CREATE TABLE IF NOT EXISTS downloads (
                media_key TEXT PRIMARY KEY,
                message_id INTEGER NOT NULL,
                category TEXT NOT NULL,
                original_filename TEXT NULL,
                relative_path TEXT NOT NULL,
                expected_bytes INTEGER NULL,
                downloaded_bytes INTEGER NOT NULL DEFAULT 0,
                status TEXT NOT NULL,
                last_error TEXT NULL,
                updated_utc TEXT NOT NULL,
                sha256 TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_downloads_status ON downloads(status);
            CREATE TABLE IF NOT EXISTS backup_state (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                status TEXT NOT NULL,
                started_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                last_error TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS activity (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                level TEXT NOT NULL,
                message TEXT NOT NULL,
                created_utc TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        var hasSha256 = false;
        await using (var columnsCommand = connection.CreateCommand())
        {
            columnsCommand.CommandText = "PRAGMA table_info(downloads);";
            await using var reader = await columnsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                hasSha256 |= string.Equals(reader.GetString(1), "sha256", StringComparison.OrdinalIgnoreCase);
        }
        if (!hasSha256)
        {
            await using var migration = connection.CreateCommand();
            migration.CommandText = "ALTER TABLE downloads ADD COLUMN sha256 TEXT NULL;";
            await migration.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task SaveMessagesAsync(IEnumerable<ArchiveMessage> messages, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO messages (message_id, date_utc, text, message_type, media_category, media_key,
                                  original_filename, mime_type, media_size, entities_json, unsupported_media_type)
            VALUES ($id, $date, $text, $type, $category, $key, $filename, $mime, $size, $entities, $unsupported)
            ON CONFLICT(message_id) DO UPDATE SET
                date_utc=excluded.date_utc, text=excluded.text, message_type=excluded.message_type,
                media_category=excluded.media_category, media_key=excluded.media_key,
                original_filename=excluded.original_filename, mime_type=excluded.mime_type,
                media_size=excluded.media_size, entities_json=excluded.entities_json,
                unsupported_media_type=excluded.unsupported_media_type;
            """;

        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var date = command.Parameters.Add("$date", SqliteType.Text);
        var text = command.Parameters.Add("$text", SqliteType.Text);
        var type = command.Parameters.Add("$type", SqliteType.Text);
        var category = command.Parameters.Add("$category", SqliteType.Text);
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var filename = command.Parameters.Add("$filename", SqliteType.Text);
        var mime = command.Parameters.Add("$mime", SqliteType.Text);
        var size = command.Parameters.Add("$size", SqliteType.Integer);
        var entities = command.Parameters.Add("$entities", SqliteType.Text);
        var unsupported = command.Parameters.Add("$unsupported", SqliteType.Text);

        foreach (var item in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            id.Value = item.MessageId;
            date.Value = item.DateUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            text.Value = item.Text;
            type.Value = item.MessageType;
            category.Value = DbValue(item.MediaCategory);
            key.Value = DbValue(item.MediaKey);
            filename.Value = DbValue(item.OriginalFilename);
            mime.Value = DbValue(item.MimeType);
            size.Value = item.MediaSize is null ? DBNull.Value : item.MediaSize.Value;
            entities.Value = DbValue(item.EntitiesJson);
            unsupported.Value = DbValue(item.UnsupportedMediaType);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        transaction.Commit();
    }

    public async Task<DownloadRecord?> GetDownloadAsync(string mediaKey, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT media_key, message_id, category, original_filename, relative_path, expected_bytes, downloaded_bytes, status, last_error, updated_utc, sha256 FROM downloads WHERE media_key=$key;";
        command.Parameters.AddWithValue("$key", mediaKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadDownload(reader) : null;
    }

    public async Task SaveDownloadAsync(DownloadRecord record, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO downloads (media_key, message_id, category, original_filename, relative_path,
                                   expected_bytes, downloaded_bytes, status, last_error, updated_utc, sha256)
            VALUES ($key, $message, $category, $filename, $path, $expected, $downloaded, $status, $error, $updated, $sha256)
            ON CONFLICT(media_key) DO UPDATE SET
                message_id=excluded.message_id, category=excluded.category,
                original_filename=excluded.original_filename, relative_path=excluded.relative_path,
                expected_bytes=excluded.expected_bytes, downloaded_bytes=excluded.downloaded_bytes,
                status=excluded.status, last_error=excluded.last_error, updated_utc=excluded.updated_utc,
                sha256=excluded.sha256;
            """;
        command.Parameters.AddWithValue("$key", record.MediaKey);
        command.Parameters.AddWithValue("$message", record.MessageId);
        command.Parameters.AddWithValue("$category", record.Category);
        command.Parameters.AddWithValue("$filename", DbValue(record.OriginalFilename));
        command.Parameters.AddWithValue("$path", record.RelativePath);
        command.Parameters.AddWithValue("$expected", record.ExpectedBytes is null ? DBNull.Value : record.ExpectedBytes.Value);
        command.Parameters.AddWithValue("$downloaded", record.DownloadedBytes);
        command.Parameters.AddWithValue("$status", record.Status);
        command.Parameters.AddWithValue("$error", DbValue(record.LastError));
        command.Parameters.AddWithValue("$updated", record.UpdatedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$sha256", DbValue(record.Sha256));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<BackupRunState?> GetBackupStateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status, started_utc, updated_utc, last_error FROM backup_state WHERE id=1;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new BackupRunState
        {
            Status = reader.GetString(0),
            StartedUtc = DateTime.Parse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind),
            UpdatedUtc = DateTime.Parse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind),
            LastError = NullIfDbNull(reader, 3)
        };
    }

    public async Task<bool> HasArchivedMessagesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM messages LIMIT 1);";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    public async Task SaveBackupStateAsync(BackupRunState state, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO backup_state (id, status, started_utc, updated_utc, last_error)
            VALUES (1, $status, $started, $updated, $error)
            ON CONFLICT(id) DO UPDATE SET
                status=excluded.status, started_utc=excluded.started_utc,
                updated_utc=excluded.updated_utc, last_error=excluded.last_error;
            """;
        command.Parameters.AddWithValue("$status", state.Status);
        command.Parameters.AddWithValue("$started", state.StartedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updated", state.UpdatedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$error", DbValue(state.LastError));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task LogAsync(ActivityEntry entry, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO activity(level, message, created_utc) VALUES($level, $message, $date);";
        command.Parameters.AddWithValue("$level", entry.Level);
        command.Parameters.AddWithValue("$message", entry.Message);
        command.Parameters.AddWithValue("$date", entry.CreatedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async IAsyncEnumerable<ArchiveMessage> ReadMessagesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT message_id, date_utc, text, message_type, media_category, media_key, original_filename, mime_type, media_size, entities_json, unsupported_media_type FROM messages ORDER BY message_id DESC;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ArchiveMessage
            {
                MessageId = reader.GetInt32(0),
                DateUtc = DateTime.Parse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind),
                Text = reader.GetString(2),
                MessageType = reader.GetString(3),
                MediaCategory = NullIfDbNull(reader, 4),
                MediaKey = NullIfDbNull(reader, 5),
                OriginalFilename = NullIfDbNull(reader, 6),
                MimeType = NullIfDbNull(reader, 7),
                MediaSize = reader.IsDBNull(8) ? null : reader.GetInt64(8),
                EntitiesJson = NullIfDbNull(reader, 9),
                UnsupportedMediaType = NullIfDbNull(reader, 10)
            };
        }
    }

    public async IAsyncEnumerable<DownloadRecord> ReadDownloadsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT media_key, message_id, category, original_filename, relative_path, expected_bytes, downloaded_bytes, status, last_error, updated_utc, sha256 FROM downloads ORDER BY message_id DESC;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return ReadDownload(reader);
        }
    }

    private static DownloadRecord ReadDownload(SqliteDataReader reader) => new()
    {
        MediaKey = reader.GetString(0),
        MessageId = reader.GetInt32(1),
        Category = reader.GetString(2),
        OriginalFilename = NullIfDbNull(reader, 3),
        RelativePath = reader.GetString(4),
        ExpectedBytes = reader.IsDBNull(5) ? null : reader.GetInt64(5),
        DownloadedBytes = reader.GetInt64(6),
        Status = reader.GetString(7),
        LastError = NullIfDbNull(reader, 8),
        UpdatedUtc = DateTime.Parse(reader.GetString(9), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind),
        Sha256 = NullIfDbNull(reader, 10)
    };

    private static object DbValue(string? value) => value is null ? DBNull.Value : value;
    private static string? NullIfDbNull(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
