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
}
