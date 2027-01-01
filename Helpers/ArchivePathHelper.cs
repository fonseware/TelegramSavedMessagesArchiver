using TelegramSavedMessagesArchiver.Models;

namespace TelegramSavedMessagesArchiver.Helpers;

public static class ArchivePathHelper
{
    public static string BuildRelativePath(MediaDescriptor media)
    {
        var directoryKey = string.Concat(media.Key.Select(character => char.IsLetterOrDigit(character) ? character : '_'));
        return Path.Combine("media", SanitizeFilename(media.Category), directoryKey, SanitizeFilename(media.SuggestedFilename));
    }

    public static string ResolveUnderRoot(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        var prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An archive path points outside the selected destination folder.");
        return fullPath;
    }

    public static string SanitizeFilename(string filename)
    {
        var basename = Path.GetFileName(filename);
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string(basename.Select(character => invalid.Contains(character) || char.IsControl(character) ? '_' : character).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(safe) ? "unnamed.bin" : safe;
    }
}
