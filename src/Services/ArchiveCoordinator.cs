using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using TelegramSavedMessagesArchiver.Data;
using TelegramSavedMessagesArchiver.Helpers;
using TelegramSavedMessagesArchiver.Models;
using TL;

namespace TelegramSavedMessagesArchiver.Services;

public sealed class ArchiveCoordinator
{
    private const string DatabaseFilename = "archive.db";
    private readonly TelegramSessionService _session;
    private readonly ActivityLogService _log;
    private readonly AsyncPauseGate _pauseGate;

    public ArchiveCoordinator(TelegramSessionService session, ActivityLogService log, AsyncPauseGate pauseGate)
    {
        _session = session;
        _log = log;
        _pauseGate = pauseGate;
    }

    public async Task RunBackupAsync(BackupOptions options, IProgress<ArchiveProgress>? progress, CancellationToken cancellationToken)
    {
        var destination = Path.GetFullPath(options.DestinationFolder);
        Directory.CreateDirectory(destination);
        var database = new ArchiveDatabase(Path.Combine(destination, DatabaseFilename));
        await database.InitializeAsync(cancellationToken);
        _log.Attach(database);
        var client = _session.GetAuthenticatedClient();

        var previousState = await database.GetBackupStateAsync(cancellationToken);
        var runStartedUtc = previousState is null || previousState.Status == "Completed"
            ? DateTime.UtcNow
            : previousState.StartedUtc;
        await database.SaveBackupStateAsync(new BackupRunState
        {
            Status = "Running",
            StartedUtc = runStartedUtc,
            UpdatedUtc = DateTime.UtcNow
        }, cancellationToken);

        client.FilePartSize = 512 * 1024;
        await _log.WriteAsync("Info", "Connected to Telegram. Scanning Saved Messages.", cancellationToken);
        var exporter = new ArchiveExporter(database, destination);
        var scanned = 0;
        var completedFiles = 0;
        var attemptedFiles = 0;
        var failedFiles = 0;
        var offsetId = 0;
        var pageNumber = 0;
        int? totalMessages = null;
        var discoveredMediaFiles = 0;

        try
        {
            while (true)
            {
                await _pauseGate.WaitAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var history = await CallWithFloodWaitAsync(
                    () => client.Messages_GetHistory(InputPeer.Self, offsetId, limit: 100),
                    cancellationToken);
                if (history.Messages.Length == 0)
                    break;

                pageNumber++;
                totalMessages = history is Messages_MessagesSlice slice
                    ? Math.Max(slice.count, scanned + history.Messages.Length)
                    : scanned + history.Messages.Length;

                var mappedPage = new List<(ArchiveMessage Message, MediaDescriptor? Media)>(history.Messages.Length);
                foreach (var messageBase in history.Messages)
                    mappedPage.Add(TelegramMediaClassifier.Classify(messageBase));

                await database.SaveMessagesAsync(mappedPage.Select(x => x.Message), cancellationToken);
                scanned += mappedPage.Count;
                var pageMediaFilesTotal = mappedPage.Count(item => item.Media is { } media && options.SelectedCategories.Contains(media.Category));
                discoveredMediaFiles += pageMediaFilesTotal;
                progress?.Report(new ArchiveProgress
                {
                    Phase = "Scanning Saved Messages",
                    MessagesScanned = scanned,
                    FilesCompleted = completedFiles,
                    FilesAttempted = attemptedFiles,
                    PageNumber = pageNumber,
                    PageMessagesTotal = mappedPage.Count,
                    PageMessagesProcessed = 0,
                    PageMediaFilesTotal = pageMediaFilesTotal,
                    PageMediaFilesCompleted = 0,
                    TotalMessages = totalMessages,
                    EstimatedTotalFiles = EstimateTotalFiles(totalMessages, scanned, discoveredMediaFiles)
                });

                var pageMessagesProcessed = 0;
                var pageMediaFilesCompleted = 0;
                for (var itemIndex = 0; itemIndex < mappedPage.Count; itemIndex++)
                {
                    var item = mappedPage[itemIndex];
                    await _pauseGate.WaitAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.Media is { } media && options.SelectedCategories.Contains(media.Category))
                    {
                        attemptedFiles++;
                        progress?.Report(new ArchiveProgress
                        {
                            Phase = "Downloading media",
                            MessagesScanned = scanned,
                            FilesCompleted = completedFiles,
                            FilesAttempted = attemptedFiles,
                            CurrentFile = media.SuggestedFilename,
                            CurrentTotalBytes = media.Size,
                            PageNumber = pageNumber,
                            PageMessagesTotal = mappedPage.Count,
                            PageMessagesProcessed = pageMessagesProcessed,
                            PageMediaFilesTotal = pageMediaFilesTotal,
                            PageMediaFilesCompleted = pageMediaFilesCompleted,
                            TotalMessages = totalMessages,
                            EstimatedTotalFiles = EstimateTotalFiles(totalMessages, scanned, discoveredMediaFiles)
                        });
                        var wasComplete = await DownloadMediaAsync(client, database, destination, item.Message, media, progress,
                            scanned, completedFiles, attemptedFiles, pageNumber, mappedPage.Count, pageMessagesProcessed,
                            pageMediaFilesTotal, pageMediaFilesCompleted, totalMessages,
                            EstimateTotalFiles(totalMessages, scanned, discoveredMediaFiles), cancellationToken);
                        if (wasComplete)
                        {
                            completedFiles++;
                            pageMediaFilesCompleted++;
                        }
                        else
                            failedFiles++;
                    }
                    else if (item.Message.UnsupportedMediaType is { } unsupported)
                    {
                        await _log.WriteAsync("Warning", $"Message {item.Message.MessageId} contains a Telegram media type not downloadable by the selected media handlers: {unsupported}.", cancellationToken);
                    }

                    pageMessagesProcessed = itemIndex + 1;
                    progress?.Report(new ArchiveProgress
                    {
                        Phase = "Processing Saved Messages",
                        MessagesScanned = scanned,
                        FilesCompleted = completedFiles,
                        FilesAttempted = attemptedFiles,
                        PageNumber = pageNumber,
                        PageMessagesTotal = mappedPage.Count,
                        PageMessagesProcessed = pageMessagesProcessed,
                        PageMediaFilesTotal = pageMediaFilesTotal,
                        PageMediaFilesCompleted = pageMediaFilesCompleted,
                        TotalMessages = totalMessages,
                        EstimatedTotalFiles = EstimateTotalFiles(totalMessages, scanned, discoveredMediaFiles)
                    });
                }

                var nextOffset = history.Messages[^1].ID;
                if (nextOffset == offsetId)
                    throw new InvalidOperationException("Telegram returned the same history page offset twice; stopping to avoid a pagination loop.");
                offsetId = nextOffset;
                if (history.Messages.Length < 100)
                    break;
            }

            var outstandingDownloads = 0;
            await foreach (var download in database.ReadDownloadsAsync(CancellationToken.None))
            {
                if (!string.Equals(download.Status, "Complete", StringComparison.OrdinalIgnoreCase))
                    outstandingDownloads++;
            }

            failedFiles = Math.Max(failedFiles, outstandingDownloads);
            await database.SaveBackupStateAsync(new BackupRunState
            {
                Status = failedFiles == 0 ? "Completed" : "CompletedWithErrors",
                StartedUtc = runStartedUtc,
                UpdatedUtc = DateTime.UtcNow,
                LastError = failedFiles == 0 ? null : $"{failedFiles} media file(s) need recovery."
            }, CancellationToken.None);
            await _log.WriteAsync("Info", $"Saved Messages scan finished: {scanned} messages scanned, {completedFiles} media files completed.", cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await database.SaveBackupStateAsync(new BackupRunState
            {
                Status = "Stopped",
                StartedUtc = runStartedUtc,
                UpdatedUtc = DateTime.UtcNow,
                LastError = "Backup was stopped. Incomplete files are available to resume."
            }, CancellationToken.None);
            await _log.WriteAsync("Warning", "Backup stopped. Incomplete media is kept for recovery on the next run.", CancellationToken.None);
            throw;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested)
        {
            await database.SaveBackupStateAsync(new BackupRunState
            {
                Status = "Stopped",
                StartedUtc = runStartedUtc,
                UpdatedUtc = DateTime.UtcNow,
                LastError = "The Telegram connection was ended while stopping the backup."
            }, CancellationToken.None);
            await _log.WriteAsync("Warning", "The Telegram request was ended. Incomplete media is kept for recovery.", CancellationToken.None);
            throw new OperationCanceledException("Backup stopped.", exception, cancellationToken);
        }
        catch (Exception exception)
        {
            await database.SaveBackupStateAsync(new BackupRunState
            {
                Status = "Failed",
                StartedUtc = runStartedUtc,
                UpdatedUtc = DateTime.UtcNow,
                LastError = exception.Message
            }, CancellationToken.None);
            throw;
        }
        finally
        {
            try
            {
                await exporter.ExportAsync(CancellationToken.None);
                await _log.WriteAsync("Info", "JSON and HTML exports were refreshed.", CancellationToken.None);
            }
            catch (Exception exception)
            {
                await _log.WriteAsync("Error", $"Export failed: {exception.Message}", CancellationToken.None);
            }
        }
    }

    public async Task ExportAsync(string destinationFolder, CancellationToken cancellationToken = default)
    {
        var destination = Path.GetFullPath(destinationFolder);
        var database = new ArchiveDatabase(Path.Combine(destination, DatabaseFilename));
        await database.InitializeAsync(cancellationToken);
        _log.Attach(database);
        await new ArchiveExporter(database, destination).ExportAsync(cancellationToken);
        await _log.WriteAsync("Info", "JSON and HTML exports were refreshed.", cancellationToken);
    }

    private async Task<bool> DownloadMediaAsync(
        WTelegram.Client client,
        ArchiveDatabase database,
        string destination,
        ArchiveMessage message,
        MediaDescriptor media,
        IProgress<ArchiveProgress>? progress,
        int scanned,
        int completed,
        int attempted,
        int pageNumber,
        int pageMessagesTotal,
        int pageMessagesProcessed,
        int pageMediaFilesTotal,
        int pageMediaFilesCompleted,
        int? totalMessages,
        int? estimatedTotalFiles,
        CancellationToken cancellationToken)
    {
        var existing = await database.GetDownloadAsync(media.Key, cancellationToken);
        var relativePath = existing?.RelativePath ?? ArchivePathHelper.BuildRelativePath(media);
        var finalPath = ArchivePathHelper.ResolveUnderRoot(destination, relativePath);
        var partialPath = finalPath + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

        if (existing?.Status == "Complete" && File.Exists(finalPath))
        {
            var fileLength = new FileInfo(finalPath).Length;
            var expectedLength = media.Size ?? existing.DownloadedBytes;
            var lengthMatches = expectedLength <= 0 || fileLength == expectedLength;
            if (lengthMatches)
            {
                var actualHash = await ArchiveRecoveryService.ComputeSha256Async(finalPath, cancellationToken);
                var hashMatches = existing.Sha256 is null || string.Equals(existing.Sha256, actualHash, StringComparison.OrdinalIgnoreCase);
                if (hashMatches)
                {
                    if (existing.Sha256 is null)
                        await database.SaveDownloadAsync(existing with { Sha256 = actualHash, UpdatedUtc = DateTime.UtcNow }, cancellationToken);
                    return true;
                }
            }

            var reason = lengthMatches ? "SHA-256 integrity check failed." : $"File length was {fileLength} bytes; Telegram reported {media.Size} bytes.";
            await _log.WriteAsync("Warning", $"Re-downloading {media.SuggestedFilename}: {reason}", cancellationToken);
            await database.SaveDownloadAsync(existing with
            {
                Status = "Failed",
                Sha256 = null,
                LastError = reason,
                UpdatedUtc = DateTime.UtcNow
            }, cancellationToken);
        }

        var state = new DownloadRecord
        {
            MediaKey = media.Key,
            MessageId = message.MessageId,
            Category = media.Category,
            OriginalFilename = media.OriginalFilename,
            RelativePath = relativePath,
            ExpectedBytes = media.Size,
            DownloadedBytes = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0,
            Status = "Downloading",
            UpdatedUtc = DateTime.UtcNow
        };
        await database.SaveDownloadAsync(state, cancellationToken);

        const int maxTransientRetries = 2;
        var transientRetries = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _pauseGate.WaitAsync(cancellationToken);
            try
            {
                var partialLength = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
                if (media.Size is long expected && partialLength > expected)
                    partialLength = 0;

                var chunkSize = client.FilePartSize;
                var resumeOffset = partialLength / chunkSize * chunkSize;
                await using var output = new FileStream(partialPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                output.SetLength(resumeOffset);
                output.Position = resumeOffset;
                await database.SaveDownloadAsync(state with { DownloadedBytes = resumeOffset, Status = "Downloading", LastError = null, UpdatedUtc = DateTime.UtcNow }, cancellationToken);

                await using var resumeStream = new ResumeAppendStream(output, resumeOffset);
                WTelegram.Client.ProgressCallback onProgress = (transmitted, total) =>
                {
                    _pauseGate.WaitSynchronously(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    var current = Math.Max(resumeOffset, transmitted);
                    if (total > 0)
                        current = Math.Min(current, total);
                    progress?.Report(new ArchiveProgress
                    {
                        Phase = "Downloading media",
                        MessagesScanned = scanned,
                        FilesCompleted = completed,
                        FilesAttempted = attempted,
                        CurrentFile = media.SuggestedFilename,
                        CurrentBytes = current,
                        CurrentTotalBytes = total > 0 ? total : media.Size,
                        PageNumber = pageNumber,
                        PageMessagesTotal = pageMessagesTotal,
                        PageMessagesProcessed = pageMessagesProcessed,
                        PageMediaFilesTotal = pageMediaFilesTotal,
                        PageMediaFilesCompleted = pageMediaFilesCompleted,
                        TotalMessages = totalMessages,
                        EstimatedTotalFiles = estimatedTotalFiles
                    });
                    state = state with { DownloadedBytes = current, UpdatedUtc = DateTime.UtcNow };
                };

                if (media.Document is { } document)
                    await client.DownloadFileAsync(document, resumeStream, progress: onProgress);
                else if (media.Photo is { } photo)
                    await client.DownloadFileAsync(photo, resumeStream, progress: onProgress);
                else
                    throw new InvalidOperationException("The media descriptor does not contain a downloadable Telegram file.");

                await output.FlushAsync(cancellationToken);
                var completedBytes = output.Length;
                if (media.Size is long expectedSize && expectedSize > 0 && completedBytes != expectedSize)
                    throw new IOException($"Telegram returned {completedBytes} bytes; expected {expectedSize}.");

                output.Close();
                var sha256 = await ArchiveRecoveryService.ComputeSha256Async(partialPath, cancellationToken);
                File.Move(partialPath, finalPath, overwrite: true);
                await database.SaveDownloadAsync(state with
                {
                    DownloadedBytes = completedBytes,
                    Status = "Complete",
                    LastError = null,
                    Sha256 = sha256,
                    UpdatedUtc = DateTime.UtcNow
                }, cancellationToken);
                await _log.WriteAsync("Info", $"Downloaded {media.Category}: {media.SuggestedFilename} ({ByteSizeFormatter.Format(completedBytes)}).", cancellationToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                var currentBytes = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
                await database.SaveDownloadAsync(state with
                {
                    DownloadedBytes = currentBytes,
                    Status = "Paused",
                    LastError = "Stopped by user; partial file retained.",
                    UpdatedUtc = DateTime.UtcNow
                }, CancellationToken.None);
                throw;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                var currentBytes = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
                await database.SaveDownloadAsync(state with
                {
                    DownloadedBytes = currentBytes,
                    Status = "Paused",
                    LastError = "Stopped by user; partial file retained.",
                    UpdatedUtc = DateTime.UtcNow
                }, CancellationToken.None);
                throw new OperationCanceledException("Backup stopped.", cancellationToken);
            }
            catch (PartialMismatchException) when (transientRetries < maxTransientRetries)
            {
                transientRetries++;
                await _log.WriteAsync("Warning", $"The saved partial for {media.SuggestedFilename} did not match Telegram; restarting this file.", cancellationToken);
                if (File.Exists(partialPath))
                    File.Delete(partialPath);
                state = state with { DownloadedBytes = 0, Status = "Downloading", LastError = null, UpdatedUtc = DateTime.UtcNow };
                await database.SaveDownloadAsync(state, cancellationToken);
            }
            catch (Exception exception) when (TryGetFloodWait(exception, out var floodWait))
            {
                var messageText = $"Telegram requested a {floodWait}-second wait for {media.SuggestedFilename}.";
                await _log.WriteAsync("Warning", messageText, cancellationToken);
                await database.SaveDownloadAsync(state with { Status = "RetryWaiting", LastError = messageText, UpdatedUtc = DateTime.UtcNow }, cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(floodWait), cancellationToken);
            }
            catch (Exception exception) when (IsTransient(exception) && transientRetries < maxTransientRetries)
            {
                transientRetries++;
                var wait = TimeSpan.FromSeconds(Math.Pow(2, transientRetries));
                await _log.WriteAsync("Warning", $"Temporary download error for {media.SuggestedFilename}; retry {transientRetries + 1}/{maxTransientRetries + 1} after {wait.TotalSeconds:0} seconds.", cancellationToken);
                await database.SaveDownloadAsync(state with { Status = "RetryWaiting", LastError = exception.Message, UpdatedUtc = DateTime.UtcNow }, cancellationToken);
                await Task.Delay(wait, cancellationToken);
            }
            catch (Exception exception)
            {
                var currentBytes = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
                await database.SaveDownloadAsync(state with
                {
                    DownloadedBytes = currentBytes,
                    Status = "Failed",
                    LastError = exception.Message,
                    UpdatedUtc = DateTime.UtcNow
                }, CancellationToken.None);
                await _log.WriteAsync("Error", $"Media download failed for message {message.MessageId} ({media.SuggestedFilename}): {exception.Message}", CancellationToken.None);
                return false;
            }
        }

    }

    private static int? EstimateTotalFiles(int? totalMessages, int messagesScanned, int discoveredMediaFiles)
    {
        if (totalMessages is not int total || messagesScanned <= 0)
            return null;
        if (total <= messagesScanned)
            return discoveredMediaFiles;
        if (discoveredMediaFiles == 0)
            return null;
        var estimate = Math.Ceiling((double)discoveredMediaFiles / messagesScanned * total);
        return Math.Max(discoveredMediaFiles, (int)Math.Min(int.MaxValue, estimate));
    }

    private async Task<T> CallWithFloodWaitAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await call();
            }
            catch (Exception exception) when (TryGetFloodWait(exception, out var seconds))
            {
                await _log.WriteAsync("Warning", $"Telegram requested a {seconds}-second wait before the next history request.", cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
            }
        }
    }

    private static bool TryGetFloodWait(Exception exception, out int seconds)
    {
        var match = Regex.Match(exception.Message, "FLOOD_(?:PREMIUM_)?WAIT_(\\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success && int.TryParse(match.Groups[1].Value, out seconds))
        {
            seconds = Math.Max(1, seconds);
            return true;
        }
        seconds = 0;
        return false;
    }

    private static bool IsTransient(Exception exception) => exception is IOException or TimeoutException or HttpRequestException;

    private sealed class ResumeAppendStream : Stream
    {
        private readonly Stream _inner;
        private long _prefixBytesToDiscard;
        private long _prefixPosition;

        public ResumeAppendStream(Stream inner, long prefixBytesToDiscard)
        {
            _inner = inner;
            _prefixBytesToDiscard = prefixBytesToDiscard;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteCoreAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteCoreAsync(buffer.AsMemory(offset, count), cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(WriteCoreAsync(buffer, cancellationToken));

        private async Task WriteCoreAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            var skipped = (int)Math.Min(_prefixBytesToDiscard, buffer.Length);
            if (skipped > 0)
            {
                var appendPosition = _inner.Position;
                _inner.Position = _prefixPosition;
                var existing = new byte[skipped];
                var bytesRead = 0;
                while (bytesRead < existing.Length)
                {
                    var read = await _inner.ReadAsync(existing.AsMemory(bytesRead), cancellationToken);
                    if (read == 0)
                        break;
                    bytesRead += read;
                }
                _inner.Position = appendPosition;
                if (bytesRead != skipped || !buffer[..skipped].Span.SequenceEqual(existing))
                    throw new PartialMismatchException();
                _prefixPosition += skipped;
            }
            _prefixBytesToDiscard -= skipped;
            if (skipped < buffer.Length)
                await _inner.WriteAsync(buffer[skipped..], cancellationToken);
        }
    }

    private sealed class PartialMismatchException : IOException { }
}
