using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TelegramSavedMessagesArchiver.Data;
using TelegramSavedMessagesArchiver.Helpers;
using TelegramSavedMessagesArchiver.Models;

namespace TelegramSavedMessagesArchiver.Services;

public sealed class ArchiveExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly ArchiveDatabase _database;
    private readonly string _destination;

    public ArchiveExporter(ArchiveDatabase database, string destination)
    {
        _database = database;
        _destination = destination;
    }

    public async Task ExportAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_destination);
        await ExportJsonAsync(cancellationToken);
        await ExportHtmlAsync(cancellationToken);
    }

    private async Task ExportJsonAsync(CancellationToken cancellationToken)
    {
        var outputPath = Path.Combine(_destination, "messages.json");
        await using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        writer.WriteStartObject();
        writer.WriteString("exportedUtc", DateTime.UtcNow);
        writer.WriteStartArray("messages");
        var count = 0;
        await foreach (var message in _database.ReadMessagesAsync(cancellationToken))
        {
            JsonSerializer.Serialize(writer, message, JsonOptions);
            if (++count % 256 == 0)
                writer.Flush();
        }
        writer.WriteEndArray();
        writer.WriteStartArray("downloads");
        await foreach (var download in _database.ReadDownloadsAsync(cancellationToken))
            JsonSerializer.Serialize(writer, download, JsonOptions);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        await stream.FlushAsync(cancellationToken);
    }

    private async Task ExportHtmlAsync(CancellationToken cancellationToken)
    {
        var outputPath = Path.Combine(_destination, "index.html");
        await using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteLineAsync("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Saved Messages Archive</title>");
        await writer.WriteLineAsync("<style>body{font:15px/1.55 system-ui,sans-serif;max-width:980px;margin:32px auto;padding:0 18px;color:#243247;background:#f4f6f9}h1{font-size:28px}.meta{color:#68778c;font-size:13px}.card{background:white;border:1px solid #e1e6ed;border-radius:10px;padding:16px 18px;margin:12px 0;overflow-wrap:anywhere}.kind{display:inline-block;background:#e9f1ff;color:#285b9d;border-radius:99px;padding:2px 9px;font-size:12px}img,video{max-width:min(100%,760px);max-height:560px;display:block;margin:12px 0;border-radius:6px}audio{width:min(100%,700px);margin:12px 0}pre{white-space:pre-wrap;font:inherit;margin:12px 0}</style></head><body>");
        await writer.WriteLineAsync("<h1>Saved Messages Archive</h1><p class=\"meta\">Generated " + DateTime.UtcNow.ToString("u", System.Globalization.CultureInfo.InvariantCulture) + "</p><main>");

        await foreach (var message in _database.ReadMessagesAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var date = HtmlEncoder.Default.Encode(message.DateUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture));
            var kind = HtmlEncoder.Default.Encode(message.MediaCategory ?? message.MessageType);
            var text = RenderMessageText(message);
            await writer.WriteAsync($"<article class=\"card\" id=\"message-{message.MessageId}\"><div class=\"meta\">#{message.MessageId} · {date} <span class=\"kind\">{kind}</span></div><pre>{text}</pre>");

            if (message.MediaKey is not null)
            {
                var record = await _database.GetDownloadAsync(message.MediaKey, cancellationToken);
                if (record?.Status == "Complete" && File.Exists(ArchivePathHelper.ResolveUnderRoot(_destination, record.RelativePath)))
                {
                    var relative = string.Join('/', record.RelativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Select(Uri.EscapeDataString));
                    var href = HtmlEncoder.Default.Encode(relative);
                    var name = HtmlEncoder.Default.Encode(message.OriginalFilename ?? Path.GetFileName(record.RelativePath));
                    var category = message.MediaCategory;
                    if (category == "Photo" || category == "GIF" && message.MimeType?.Equals("image/gif", StringComparison.OrdinalIgnoreCase) == true)
                        await writer.WriteAsync($"<a href=\"{href}\"><img loading=\"lazy\" src=\"{href}\" alt=\"{name}\"></a>");
                    else if (category is "Video" or "GIF")
                        await writer.WriteAsync($"<video controls preload=\"metadata\" src=\"{href}\"></video><p><a href=\"{href}\">{name}</a></p>");
                    else if (category is "Audio" or "Voice")
                        await writer.WriteAsync($"<audio controls preload=\"metadata\" src=\"{href}\"></audio><p><a href=\"{href}\">{name}</a></p>");
                    else
                        await writer.WriteAsync($"<p><a href=\"{href}\">Download {name}</a></p>");
                }
                else if (record is not null)
                {
                    var status = HtmlEncoder.Default.Encode(record.Status);
                    var error = record.LastError is null ? "" : " · " + HtmlEncoder.Default.Encode(record.LastError);
                    await writer.WriteAsync($"<p class=\"meta\">Media {status}{error}</p>");
                }
            }
            else if (message.UnsupportedMediaType is not null)
            {
                await writer.WriteAsync("<p class=\"meta\">Telegram media type recorded in metadata: " + HtmlEncoder.Default.Encode(message.UnsupportedMediaType) + "</p>");
            }

            await writer.WriteLineAsync("</article>");
        }

        await writer.WriteLineAsync("</main></body></html>");
        await writer.FlushAsync(cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static string RenderMessageText(ArchiveMessage message)
    {
        if (message.EntitiesJson is null)
            return HtmlEncoder.Default.Encode(message.Text);

        try
        {
            using var document = JsonDocument.Parse(message.EntitiesJson);
            var links = document.RootElement.EnumerateArray()
                .Where(entity => entity.TryGetProperty("type", out var type) &&
                                 (type.GetString() is "Url" or "TextUrl"))
                .Select(entity => new
                {
                    Offset = entity.GetProperty("offset").GetInt32(),
                    Length = entity.GetProperty("length").GetInt32(),
                    Url = entity.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String ? url.GetString() : null
                })
                .Where(entity => entity.Offset >= 0 && entity.Length > 0 && entity.Offset + entity.Length <= message.Text.Length)
                .OrderBy(entity => entity.Offset)
                .ToArray();

            var output = new StringBuilder(message.Text.Length + 64);
            var position = 0;
            foreach (var link in links)
            {
                if (link.Offset < position)
                    continue;
                output.Append(HtmlEncoder.Default.Encode(message.Text[position..link.Offset]));
                var visibleText = message.Text.Substring(link.Offset, link.Length);
                var target = link.Url ?? visibleText;
                if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
                    uri.Scheme is "http" or "https")
                {
                    output.Append("<a rel=\"noopener noreferrer\" href=\"")
                        .Append(HtmlEncoder.Default.Encode(uri.AbsoluteUri))
                        .Append("\">")
                        .Append(HtmlEncoder.Default.Encode(visibleText))
                        .Append("</a>");
                }
                else
                {
                    output.Append(HtmlEncoder.Default.Encode(visibleText));
                }
                position = link.Offset + link.Length;
            }
            output.Append(HtmlEncoder.Default.Encode(message.Text[position..]));
            return output.ToString();
        }
        catch (JsonException)
        {
            return HtmlEncoder.Default.Encode(message.Text);
        }
    }
}
