using System.Security.Cryptography;
using TelegramSavedMessagesArchiver.Data;
using TelegramSavedMessagesArchiver.Helpers;
using TelegramSavedMessagesArchiver.Models;

namespace TelegramSavedMessagesArchiver.Services;

public sealed class ArchiveRecoveryService
{
    public async Task<ArchiveRecoverySnapshot> InspectAsync(string destination, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(destination);
        var databasePath = Path.Combine(root, "archive.db");
        if (!File.Exists(databasePath))
            return new ArchiveRecoverySnapshot { StatusMessage = "No previous backup found at this location." };

        var database = new ArchiveDatabase(databasePath);
        await database.InitializeAsync(cancellationToken);
        var runState = await database.GetBackupStateAsync(cancellationToken);
        var records = new List<DownloadRecord>();
        await foreach (var record in database.ReadDownloadsAsync(cancellationToken))
            records.Add(record);

        var hasMessages = await database.HasArchivedMessagesAsync(cancellationToken);
        var hasStarted = runState is not null || records.Count > 0 || hasMessages;
        var settingsLocked = runState?.Status is "Running" or "Interrupted";
        if (runState?.Status == "Running")
        {
            runState = runState with { Status = "Interrupted", UpdatedUtc = DateTime.UtcNow, LastError = "The previous process ended before the backup finished." };
            await database.SaveBackupStateAsync(runState, cancellationToken);
        }
        else if (runState is null && hasStarted)
        {
            runState = new BackupRunState
            {
                Status = "Stopped",
                StartedUtc = records.Count > 0 ? records.Min(record => record.UpdatedUtc) : DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
                LastError = "Recovered from an archive created by an earlier application version."
            };
            await database.SaveBackupStateAsync(runState, cancellationToken);
        }

        var completed = 0;
        var incomplete = 0;
        var hasPart = false;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finalPath = ArchivePathHelper.ResolveUnderRoot(root, record.RelativePath);
            var partialPath = finalPath + ".part";
            hasPart |= record.Status != "Complete" && File.Exists(partialPath);

            if (record.Status != "Complete")
            {
                incomplete++;
                continue;
            }

            if (!File.Exists(finalPath))
            {
                await MarkInvalidAsync(database, record, "Completed file is missing from the archive.", cancellationToken);
                incomplete++;
                continue;
            }

            var fileInfo = new FileInfo(finalPath);
            if (record.ExpectedBytes is long expected && fileInfo.Length != expected ||
                record.DownloadedBytes > 0 && fileInfo.Length != record.DownloadedBytes)
            {
                var reason = record.ExpectedBytes is long telegramBytes && fileInfo.Length != telegramBytes
                    ? $"Completed file length is {fileInfo.Length} bytes; Telegram reported {telegramBytes} bytes."
                    : $"Completed file length is {fileInfo.Length} bytes; the database recorded {record.DownloadedBytes} bytes.";
                await MarkInvalidAsync(database, record, reason, cancellationToken);
                incomplete++;
                continue;
            }

            string actualHash;
            try
            {
                actualHash = await ComputeSha256Async(finalPath, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                await MarkInvalidAsync(database, record, $"Could not verify completed file: {exception.Message}", cancellationToken);
                incomplete++;
                continue;
            }
            if (record.Sha256 is not null && !string.Equals(record.Sha256, actualHash, StringComparison.OrdinalIgnoreCase))
            {
                await MarkInvalidAsync(database, record, "SHA-256 integrity check failed; the file will be downloaded again.", cancellationToken);
                incomplete++;
                continue;
            }

            if (record.Sha256 is null)
                await database.SaveDownloadAsync(record with { Sha256 = actualHash, UpdatedUtc = DateTime.UtcNow }, cancellationToken);
            completed++;
        }

        var status = runState?.Status;
        var canResume = hasStarted && (status != "Completed" || incomplete > 0 || hasPart);
        var statusMessage = status switch
        {
            "Running" or "Interrupted" => $"Previous backup was interrupted. {completed:N0} files verified; {incomplete:N0} need recovery.",
            "Stopped" => $"Previous backup stopped. {completed:N0} files verified; {incomplete:N0} remain to resume.",
            "Failed" => $"Previous backup ended with an error. {completed:N0} files verified; {incomplete:N0} remain to resume.",
            "CompletedWithErrors" => $"Backup finished with incomplete files. {completed:N0} files verified; {incomplete:N0} remain to resume.",
            "Completed" when incomplete > 0 || hasPart => $"Backup has files to recover. {completed:N0} files verified; {incomplete:N0} need recovery.",
            "Completed" => $"Backup complete. {completed:N0} files verified.",
            _ => "Existing archive found. Files will be checked when the backup resumes."
        };

        return new ArchiveRecoverySnapshot
        {
            HasStarted = hasStarted,
            CanResume = canResume,
            SettingsLocked = settingsLocked,
            HasArchiveData = true,
            CompletedFiles = completed,
            IncompleteFiles = incomplete,
            StatusMessage = statusMessage
        };
    }

    private static async Task MarkInvalidAsync(ArchiveDatabase database, DownloadRecord record, string message, CancellationToken cancellationToken)
    {
        await database.SaveDownloadAsync(record with
        {
            Status = "Failed",
            LastError = message,
            Sha256 = null,
            UpdatedUtc = DateTime.UtcNow
        }, cancellationToken);
    }

    public static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }
}
