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
        client.FilePartSize = 512 * 1024;
        await _log.WriteAsync("Info", "Connected to Telegram. Scanning Saved Messages.", cancellationToken);
        var exporter = new ArchiveExporter(database, destination);
        var scanned = 0;
        var completedFiles = 0;
        var attemptedFiles = 0;
        var offsetId = 0;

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

                var mappedPage = new List<(ArchiveMessage Message, MediaDescriptor? Media)>(history.Messages.Length);
                foreach (var messageBase in history.Messages)
                    mappedPage.Add(TelegramMediaClassifier.Classify(messageBase));

                await database.SaveMessagesAsync(mappedPage.Select(x => x.Message), cancellationToken);
                scanned += mappedPage.Count;
                progress?.Report(new ArchiveProgress { Phase = "Scanning Saved Messages", MessagesScanned = scanned, FilesCompleted = completedFiles, FilesAttempted = attemptedFiles });

                foreach (var item in mappedPage)
                {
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
                            CurrentTotalBytes = media.Size
                        });
                        var wasComplete = await DownloadMediaAsync(client, database, destination, item.Message, media, progress,
                            scanned, completedFiles, attemptedFiles, cancellationToken);
                        if (wasComplete)
                            completedFiles++;
                    }
                    else if (item.Message.UnsupportedMediaType is { } unsupported)
                    {
                        await _log.WriteAsync("Warning", $"Message {item.Message.MessageId} contains a Telegram media type not downloadable by the selected media handlers: {unsupported}.", cancellationToken);
                    }
                }

                var nextOffset = history.Messages[^1].ID;
                if (nextOffset == offsetId)
                    throw new InvalidOperationException("Telegram returned the same history page offset twice; stopping to avoid a pagination loop.");
                offsetId = nextOffset;
                if (history.Messages.Length < 100)
                    break;
            }

            await _log.WriteAsync("Info", $"Saved Messages scan finished: {scanned} messages scanned, {completedFiles} media files completed.", cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await _log.WriteAsync("Warning", "Backup stopped. Incomplete media is kept for recovery on the next run.", CancellationToken.None);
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
        CancellationToken cancellationToken)
    {
        var existing = await database.GetDownloadAsync(media.Key, cancellationToken);
        var relativePath = existing?.RelativePath ?? ArchivePathHelper.BuildRelativePath(media);
        var finalPath = ArchivePathHelper.ResolveUnderRoot(destination, relativePath);
        var partialPath = finalPath + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

        if (existing?.Status == "Complete" && File.Exists(finalPath) &&
            (media.Size is null || new FileInfo(finalPath).Length == media.Size.Value))
        {
            return true;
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
                        CurrentTotalBytes = total > 0 ? total : media.Size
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
                File.Move(partialPath, finalPath, overwrite: true);
                await database.SaveDownloadAsync(state with
                {
                    DownloadedBytes = completedBytes,
                    Status = "Complete",
                    LastError = null,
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
