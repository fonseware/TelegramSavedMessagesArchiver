using System.Text.Json;
using TelegramSavedMessagesArchiver.Models;
using TL;
using TgMessage = TL.Message;

namespace TelegramSavedMessagesArchiver.Services;

public static class TelegramMediaClassifier
{
    public static (ArchiveMessage Message, MediaDescriptor? Media) Classify(MessageBase messageBase)
    {
        var message = messageBase as TgMessage;
        var text = message?.message ?? (messageBase is MessageService service
            ? $"[Service message: {service.action.GetType().Name}]"
            : $"[{messageBase.GetType().Name}]");

        var archived = new ArchiveMessage
        {
            MessageId = messageBase.ID,
            DateUtc = DateTime.SpecifyKind(GetDate(messageBase), DateTimeKind.Utc),
            Text = text,
            MessageType = messageBase.GetType().Name,
            EntitiesJson = message?.entities is { Length: > 0 } entities
                ? JsonSerializer.Serialize(entities.Select(entity => new
                {
                    type = entity.Type,
                    offset = entity.Offset,
                    length = entity.Length,
                    url = entity is MessageEntityTextUrl textUrl ? textUrl.url : null
                }))
                : null
        };

        if (message?.media is MessageMediaPhoto { photo: Photo photo })
        {
            var media = new MediaDescriptor
            {
                Key = $"photo:{photo.id}:largest",
                Category = "Photo",
                SuggestedFilename = $"{photo.id}.jpg",
                MimeType = "image/jpeg",
                Size = photo.LargestPhotoSize?.FileSize,
                Photo = photo
            };
            return (archived with
            {
                MediaCategory = media.Category,
                MediaKey = media.Key,
                OriginalFilename = media.SuggestedFilename,
                MimeType = media.MimeType,
                MediaSize = media.Size
            }, media);
        }

        if (message?.media is MessageMediaDocument { document: Document document })
        {
            var category = GetDocumentCategory(document);
            var originalFilename = string.IsNullOrWhiteSpace(document.Filename) ? null : document.Filename;
            var extension = GetSafeExtension(originalFilename, document.mime_type);
            var suggestedFilename = originalFilename ?? $"{document.id}.{extension}";
            var media = new MediaDescriptor
            {
                Key = $"document:{document.id}",
                Category = category,
                SuggestedFilename = suggestedFilename,
                OriginalFilename = originalFilename,
                MimeType = document.mime_type,
                Size = document.size,
                Document = document
            };
            return (archived with
            {
                MediaCategory = media.Category,
                MediaKey = media.Key,
                OriginalFilename = media.OriginalFilename,
                MimeType = media.MimeType,
                MediaSize = media.Size
            }, media);
        }

        var unsupportedType = message?.media is null
            ? null
            : message.media.GetType().Name;
        return (archived with { UnsupportedMediaType = unsupportedType }, null);
    }

    private static string GetDocumentCategory(Document document)
    {
        var attributes = document.attributes ?? [];
        if (attributes.OfType<DocumentAttributeAudio>().Any(audio => audio.flags.HasFlag(DocumentAttributeAudio.Flags.voice)))
            return "Voice";
        if (attributes.OfType<DocumentAttributeAnimated>().Any() ||
            document.mime_type.Equals("image/gif", StringComparison.OrdinalIgnoreCase))
            return "GIF";
        if (attributes.OfType<DocumentAttributeSticker>().Any())
            return "Sticker";
        if (attributes.OfType<DocumentAttributeVideo>().Any() ||
            document.mime_type.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            return "Video";
        if (attributes.OfType<DocumentAttributeAudio>().Any() ||
            document.mime_type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            return "Audio";
        if (!string.IsNullOrWhiteSpace(document.mime_type))
            return "Document";
        return "Other";
    }

    private static DateTime GetDate(MessageBase messageBase) => messageBase switch
    {
        TgMessage message => message.date,
        MessageService service => service.date,
        _ => DateTime.UnixEpoch
    };

    private static string GetSafeExtension(string? filename, string mimeType)
    {
        var extension = filename is null ? "" : Path.GetExtension(filename).TrimStart('.');
        if (extension.Length is > 0 and <= 12 && extension.All(char.IsLetterOrDigit))
            return extension.ToLowerInvariant();

        var subtype = mimeType.Split('/', 2).LastOrDefault()?.Split(';', 2)[0] ?? "bin";
        var normalized = subtype.ToLowerInvariant() switch
        {
            "jpeg" => "jpg",
            "mpeg" => "mp3",
            "ogg" => "ogg",
            "octet-stream" => "bin",
            _ => subtype
        };
        return normalized.Length is > 0 and <= 12 && normalized.All(char.IsLetterOrDigit) ? normalized : "bin";
    }
}
