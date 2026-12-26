using System.Text;
using CompanioNation.Shared;

namespace CompanioNation.Shared.Tests;

public class ImageFileKindsTests
{
    [Theory]
    [InlineData("image/heic", "IMG_0001.HEIC")]
    [InlineData("image/heif", "photo.heif")]
    [InlineData("IMAGE/HEIC", "x.bin")]
    [InlineData("image/heic-sequence", null)]
    [InlineData("image/heif-sequence", null)]
    [InlineData("", "IMG_20260523_000349 (1).heic")]
    [InlineData(null, "photo.HEIF")]
    [InlineData("application/octet-stream", "IMG_0002.heic")]
    public void IsHeic_RecognisesHeicContentTypeOrExtension(string? contentType, string? fileName)
    {
        Assert.True(ImageFileKinds.IsHeic(contentType, fileName));
    }

    [Theory]
    [InlineData("image/jpeg", "photo.jpg")]
    [InlineData("image/png", "photo.png")]
    [InlineData("image/avif", "photo.avif")]
    [InlineData("image/webp", "photo.webp")]
    [InlineData("", "photo.jpg")]
    [InlineData(null, null)]
    public void IsHeic_IsFalseForOtherImages(string? contentType, string? fileName)
    {
        Assert.False(ImageFileKinds.IsHeic(contentType, fileName));
    }

    [Theory]
    [InlineData("image/jpeg", "photo.jpg", true)]
    [InlineData("image/heic", "photo.heic", true)]
    [InlineData("IMAGE/HEIF", null, true)]
    [InlineData("application/pdf", "doc.pdf", false)]
    [InlineData("", "photo.png", true)]
    [InlineData("", "photo.heic", true)]
    [InlineData("", "notes.txt", false)]
    [InlineData(null, null, false)]
    public void IsImage_AcceptsImageContentTypeOrKnownExtension(string? contentType, string? fileName, bool expected)
    {
        Assert.Equal(expected, ImageFileKinds.IsImage(contentType, fileName));
    }

    [Fact]
    public void WhenJpegBytesHaveHeicExtensionThenClassifiedAsJpegNotHeic()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

        Assert.Equal(ImageFileKinds.ImageContentKind.Jpeg, ImageFileKinds.DetectContent(jpeg));
        Assert.True(ImageFileKinds.IsImage(jpeg, "image/heic", "photo.heic"));
        Assert.False(ImageFileKinds.IsHeic(jpeg, "image/heic", "photo.heic"));
    }

    [Fact]
    public void WhenHeicBytesHaveJpegExtensionThenClassifiedAsHeic()
    {
        byte[] heic = IsoBmff("heic", "mif1");

        Assert.Equal(ImageFileKinds.ImageContentKind.Heic, ImageFileKinds.DetectContent(heic));
        Assert.True(ImageFileKinds.IsImage(heic, "image/jpeg", "photo.jpg"));
        Assert.True(ImageFileKinds.IsHeic(heic, "image/jpeg", "photo.jpg"));
    }

    [Fact]
    public void WhenContentIsKnownImageFormatThenDetectContentReturnsThatKind()
    {
        Assert.Equal(ImageFileKinds.ImageContentKind.Jpeg, ImageFileKinds.DetectContent([0xFF, 0xD8, 0xFF]));
        Assert.Equal(ImageFileKinds.ImageContentKind.Png, ImageFileKinds.DetectContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.Equal(ImageFileKinds.ImageContentKind.Gif, ImageFileKinds.DetectContent("GIF87a"u8));
        Assert.Equal(ImageFileKinds.ImageContentKind.Gif, ImageFileKinds.DetectContent("GIF89a"u8));
        Assert.Equal(ImageFileKinds.ImageContentKind.WebP, ImageFileKinds.DetectContent("RIFF$\0\0\0WEBP"u8));
        Assert.Equal(ImageFileKinds.ImageContentKind.Bmp, ImageFileKinds.DetectContent("BM"u8));
    }

    [Fact]
    public void WhenHeicOrGenericHeifBrandThenDetectContentReturnsHeic()
    {
        Assert.Equal(ImageFileKinds.ImageContentKind.Heic, ImageFileKinds.DetectContent(IsoBmff("heic", "mif1")));
        Assert.Equal(ImageFileKinds.ImageContentKind.Heic, ImageFileKinds.DetectContent(IsoBmff("heix")));
        Assert.Equal(ImageFileKinds.ImageContentKind.Heic, ImageFileKinds.DetectContent(IsoBmff("mif1")));
        Assert.Equal(ImageFileKinds.ImageContentKind.Heic, ImageFileKinds.DetectContent(IsoBmff("mif1", "heic")));
    }

    [Fact]
    public void WhenAvifBrandThenDetectContentReturnsAvif()
    {
        Assert.Equal(ImageFileKinds.ImageContentKind.Avif, ImageFileKinds.DetectContent(IsoBmff("avif", "mif1")));
        Assert.Equal(ImageFileKinds.ImageContentKind.Avif, ImageFileKinds.DetectContent(IsoBmff("avis")));
        Assert.Equal(ImageFileKinds.ImageContentKind.Avif, ImageFileKinds.DetectContent(IsoBmff("mif1", "avif")));
    }

    [Fact]
    public void WhenContentIsNotAnImageThenDetectContentReturnsUnknown()
    {
        Assert.Equal(ImageFileKinds.ImageContentKind.Unknown, ImageFileKinds.DetectContent([]));
        Assert.Equal(ImageFileKinds.ImageContentKind.Unknown, ImageFileKinds.DetectContent("this is not an image"u8));
        Assert.Equal(ImageFileKinds.ImageContentKind.Unknown, ImageFileKinds.DetectContent("%PDF-1.7"u8));
        Assert.Equal(ImageFileKinds.ImageContentKind.Unknown, ImageFileKinds.DetectContent(IsoBmff("isom", "mp42")));
        Assert.Equal(ImageFileKinds.ImageContentKind.Unknown, ImageFileKinds.DetectContent("ftyp"u8));
    }

    [Fact]
    public void WhenContentUnknownThenClassificationFallsBackToMetadata()
    {
        byte[] text = "this is not an image"u8.ToArray();

        Assert.False(ImageFileKinds.IsImage(text, "text/plain", "not-an-image.txt"));
        Assert.False(ImageFileKinds.IsHeic(text, "text/plain", "not-an-image.txt"));

        Assert.True(ImageFileKinds.IsImage(text, "image/svg+xml", "icon.svg"));
        Assert.False(ImageFileKinds.IsHeic(text, "image/svg+xml", "icon.svg"));

        Assert.True(ImageFileKinds.IsImage(text, "image/heic", "photo.heic"));
        Assert.True(ImageFileKinds.IsHeic(text, "image/heic", "photo.heic"));
    }

    private static byte[] IsoBmff(string majorBrand, params string[] compatibleBrands)
    {
        int boxSize = 16 + compatibleBrands.Length * 4;
        var bytes = new List<byte>(boxSize)
        {
            (byte)(boxSize >> 24),
            (byte)(boxSize >> 16),
            (byte)(boxSize >> 8),
            (byte)boxSize
        };
        bytes.AddRange(Encoding.ASCII.GetBytes("ftyp"));
        bytes.AddRange(Encoding.ASCII.GetBytes(majorBrand));
        bytes.AddRange(new byte[4]);
        foreach (string brand in compatibleBrands)
            bytes.AddRange(Encoding.ASCII.GetBytes(brand));
        return bytes.ToArray();
    }
}
