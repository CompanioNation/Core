namespace CompanioNation.Shared;

/// <summary>
/// Classifies a picked photo file from the browser-provided metadata (content type and file
/// name). HEIC/HEIF is the iPhone / Apple Photos default and the picker accepts it, but
/// browsers other than Safari cannot decode it, so the client routes those files through a
/// dedicated decoder instead of the native image pipeline.
/// </summary>
public static class ImageFileKinds
{
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".heic", ".heif"];
    private static readonly string[] HeicExtensions = [".heic", ".heif"];

    public static bool IsHeic(string? contentType, string? fileName)
    {
        string type = (contentType ?? string.Empty).Trim();
        if (type.Equals("image/heic", StringComparison.OrdinalIgnoreCase)
            || type.Equals("image/heif", StringComparison.OrdinalIgnoreCase)
            || type.Equals("image/heic-sequence", StringComparison.OrdinalIgnoreCase)
            || type.Equals("image/heif-sequence", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return HasExtension(fileName, HeicExtensions);
    }

    public static bool IsImage(string? contentType, string? fileName)
    {
        string type = (contentType ?? string.Empty).Trim();
        if (type.Length > 0)
            return type.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

        // Some pickers report an empty content type; fall back to the file extension.
        return HasExtension(fileName, ImageExtensions);
    }

    private static bool HasExtension(string? fileName, string[] extensions)
    {
        string name = fileName ?? string.Empty;
        return extensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }
}
