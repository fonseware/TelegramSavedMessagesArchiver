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
    public string? Sha256 { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

public sealed record BackupRunState
{
    public string Status { get; init; } = "Running";
    public DateTime StartedUtc { get; init; }
    public DateTime UpdatedUtc { get; init; }
    public string? LastError { get; init; }
}

public sealed record ArchiveRecoverySnapshot
{
    public bool HasStarted { get; init; }
    public bool CanResume { get; init; }
    public bool SettingsLocked { get; init; }
    public bool HasArchiveData { get; init; }
    public int CompletedFiles { get; init; }
    public int IncompleteFiles { get; init; }
    public string StatusMessage { get; init; } = "";
}

public sealed record UserPreferences
{
    public string? DestinationFolder { get; init; }
    public string[] SelectedCategories { get; init; } = [];
    public string AppearanceMode { get; init; } = "System";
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
    public int PageMessagesTotal { get; init; }
    public int PageMessagesProcessed { get; init; }
    public int PageNumber { get; init; }
    public int PageMediaFilesTotal { get; init; }
    public int PageMediaFilesCompleted { get; init; }
    public int? TotalMessages { get; init; }
    public int? EstimatedTotalFiles { get; init; }
}

public sealed record BackupOptions
{
    public required string DestinationFolder { get; init; }
    public required IReadOnlySet<string> SelectedCategories { get; init; }
}

public sealed record ActivityEntry(string Level, string Message, DateTime CreatedUtc);
