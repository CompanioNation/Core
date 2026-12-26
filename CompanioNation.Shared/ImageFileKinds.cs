namespace CompanioNation.Shared;

/// <summary>
/// Classifies a picked photo file. File content (magic bytes) is authoritative: a JPEG saved
/// with a .heic extension, or a HEIC saved as .jpg, must take the decode path its content
/// requires rather than the one its browser-reported type/extension implies. The metadata
/// overloads are a fallback for formats the sniffer does not recognise. HEIC/HEIF is the
/// iPhone / Apple Photos default and the picker accepts it, but browsers other than Safari
/// cannot decode it, so the client routes those files through a dedicated decoder instead of
/// the native image pipeline.
/// </summary>
public static class ImageFileKinds
{
    public enum ImageContentKind
    {
        Unknown,
        Jpeg,
        Png,
        Gif,
        WebP,
        Bmp,
        Avif,
        Heic,
    }

    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".heic", ".heif"];
    private static readonly string[] HeicExtensions = [".heic", ".heif"];

    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Identifies a supported image format from the file's leading bytes. Returns
    /// <see cref="ImageContentKind.Unknown"/> when the bytes match no known image signature
    /// (including non-image files such as PDFs or MP4s).
    /// </summary>
    public static ImageContentKind DetectContent(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(JpegSignature))
            return ImageContentKind.Jpeg;

        if (content.StartsWith(PngSignature))
            return ImageContentKind.Png;

        if (content.StartsWith("GIF87a"u8) || content.StartsWith("GIF89a"u8))
            return ImageContentKind.Gif;

        if (content.Length >= 12 && content.StartsWith("RIFF"u8) && content.Slice(8, 4).SequenceEqual("WEBP"u8))
            return ImageContentKind.WebP;

        if (content.StartsWith("BM"u8))
            return ImageContentKind.Bmp;

        return DetectIsoBmffImage(content);
    }

    /// <summary>
    /// True when the file is an image: decided from the bytes first, falling back to the
    /// browser-provided content type/extension only when the bytes are not a recognised format.
    /// </summary>
    public static bool IsImage(ReadOnlySpan<byte> content, string? contentType, string? fileName)
        => DetectContent(content) != ImageContentKind.Unknown || IsImage(contentType, fileName);

    /// <summary>
    /// True when the file must be routed through the HEIC/HEIF decoder: decided from the bytes
    /// first, falling back to the browser-provided content type/extension only when the bytes
    /// are not a recognised format.
    /// </summary>
    public static bool IsHeic(ReadOnlySpan<byte> content, string? contentType, string? fileName)
    {
        ImageContentKind kind = DetectContent(content);
        return kind != ImageContentKind.Unknown
            ? kind == ImageContentKind.Heic
            : IsHeic(contentType, fileName);
    }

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

    // HEIF/AVIF are ISO BMFF files: [size:4]["ftyp"][major brand:4][minor version:4][compatible brands:4*n].
    private static ImageContentKind DetectIsoBmffImage(ReadOnlySpan<byte> content)
    {
        if (content.Length < 12 || !content.Slice(4, 4).SequenceEqual("ftyp"u8))
            return ImageContentKind.Unknown;

        uint boxSize = ((uint)content[0] << 24) | ((uint)content[1] << 16) | ((uint)content[2] << 8) | content[3];
        int end = content.Length;
        if (boxSize >= 16 && boxSize < (uint)end)
            end = (int)boxSize;

        bool isAvif = false;
        bool isGenericHeif = false;

        for (int offset = 8; offset + 4 <= end; offset += 4)
        {
            // Bytes 12-15 are the minor version, not a brand.
            if (offset == 12)
                continue;

            ReadOnlySpan<byte> brand = content.Slice(offset, 4);
            if (IsHeicBrand(brand))
                return ImageContentKind.Heic;
            if (IsAvifBrand(brand))
                isAvif = true;
            else if (IsGenericHeifBrand(brand))
                isGenericHeif = true;
        }

        if (isAvif)
            return ImageContentKind.Avif;
        if (isGenericHeif)
            return ImageContentKind.Heic;
        return ImageContentKind.Unknown;
    }

    private static bool IsHeicBrand(ReadOnlySpan<byte> brand)
        => brand.SequenceEqual("heic"u8)
        || brand.SequenceEqual("heix"u8)
        || brand.SequenceEqual("hevc"u8)
        || brand.SequenceEqual("hevx"u8)
        || brand.SequenceEqual("heim"u8)
        || brand.SequenceEqual("heis"u8)
        || brand.SequenceEqual("hevm"u8)
        || brand.SequenceEqual("hevs"u8);

    private static bool IsAvifBrand(ReadOnlySpan<byte> brand)
        => brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8);

    private static bool IsGenericHeifBrand(ReadOnlySpan<byte> brand)
        => brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8);

    private static bool HasExtension(string? fileName, string[] extensions)
    {
        string name = fileName ?? string.Empty;
        return extensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }
}
