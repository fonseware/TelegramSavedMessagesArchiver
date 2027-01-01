using Microsoft.Data.Sqlite;
using TelegramSavedMessagesArchiver.Data;
using TelegramSavedMessagesArchiver.Helpers;

namespace TelegramSavedMessagesArchiver.Services;

public sealed class ArchiveDeletionService
{
    public async Task DeleteArchiveAsync(string destination, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(destination);
        var databasePath = Path.Combine(root, "archive.db");
        if (File.Exists(databasePath))
        {
            var database = new ArchiveDatabase(databasePath);
            await database.InitializeAsync(cancellationToken);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var record in database.ReadDownloadsAsync(cancellationToken))
            {
                var fullPath = ArchivePathHelper.ResolveUnderRoot(root, record.RelativePath);
                paths.Add(fullPath);
                paths.Add(fullPath + ".part");
            }

            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(path))
                    File.Delete(path);
            }

            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var path = databasePath + suffix;
                if (File.Exists(path))
                    File.Delete(path);
            }
        }

        foreach (var file in new[] { "messages.json", "index.html" })
        {
            var path = Path.Combine(root, file);
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    public Task FlushArchiveCacheAsync(string destination, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(destination);
        if (!Directory.Exists(root))
            return Task.CompletedTask;

        var mediaRoot = Path.Combine(root, "media");
        if (Directory.Exists(mediaRoot))
        {
            if ((File.GetAttributes(mediaRoot) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The archive media directory is a link. Flush stopped to keep files outside the archive untouched.");

            var enumerationOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            foreach (var path in Directory.EnumerateFiles(mediaRoot, "*", enumerationOptions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var safePath = ArchivePathHelper.ResolveUnderRoot(root, Path.GetRelativePath(root, path));
                File.Delete(safePath);
            }

            foreach (var directory in Directory.EnumerateDirectories(mediaRoot, "*", enumerationOptions)
                         .OrderByDescending(path => path.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }

            if (!Directory.EnumerateFileSystemEntries(mediaRoot).Any())
                Directory.Delete(mediaRoot);
        }

        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { "archive.db", "archive.db-wal", "archive.db-shm", "messages.json", "index.html" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(root, file);
            if (File.Exists(path))
                File.Delete(path);
        }
        return Task.CompletedTask;
    }
}
