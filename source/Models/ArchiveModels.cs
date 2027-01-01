using TL;

namespace TelegramSavedMessagesArchiver.Models;

public sealed record ArchiveMessage
{
    public int MessageId { get; init; }
    public DateTime DateUtc { get; init; }
    public string Text { get; init; } = "";
    public string MessageType { get; init; } = "Message";
    public string? MediaCategory { get; init; }
    public string? MediaKey { get; init; }
    public string? OriginalFilename { get; init; }
    public string? MimeType { get; init; }
    public long? MediaSize { get; init; }
    public string? EntitiesJson { get; init; }
    public string? UnsupportedMediaType { get; init; }
}

public sealed record MediaDescriptor
{
    public required string Key { get; init; }
    public required string Category { get; init; }
    public required string SuggestedFilename { get; init; }
    public string? OriginalFilename { get; init; }
    public string? MimeType { get; init; }
    public long? Size { get; init; }
    public Photo? Photo { get; init; }
    public Document? Document { get; init; }
}

public sealed record DownloadRecord
{
    public string MediaKey { get; init; } = "";
    public int MessageId { get; init; }
    public string Category { get; init; } = "";
    public string? OriginalFilename { get; init; }
    public string RelativePath { get; init; } = "";
    public long? ExpectedBytes { get; init; }
    public long DownloadedBytes { get; init; }
    public string Status { get; init; } = "Pending";
    public string? LastError { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

public sealed record ArchiveProgress
{
    public string Phase { get; init; } = "";
    public int MessagesScanned { get; init; }
    public int FilesCompleted { get; init; }
    public int FilesAttempted { get; init; }
    public string? CurrentFile { get; init; }
    public long CurrentBytes { get; init; }
    public long? CurrentTotalBytes { get; init; }
}

public sealed record BackupOptions
{
    public required string DestinationFolder { get; init; }
    public required IReadOnlySet<string> SelectedCategories { get; init; }
}

public sealed record ActivityEntry(string Level, string Message, DateTime CreatedUtc);
