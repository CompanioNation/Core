using CompanioNation.Shared;

namespace CompanioNation.Shared.Tests;

public class EmailUnsubscribeTests
{
    private static readonly string Secret = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    [Fact]
    public void WhenAccountIdAndEmailAreValidThenTokenOpensWithBoth()
    {
        string? token = EmailUnsubscribe.CreateToken(42, "person@example.com", Secret);

        Assert.NotNull(token);
        Assert.True(EmailUnsubscribe.TryOpenToken(token, Secret, out int userId, out string? email));
        Assert.Equal(42, userId);
        Assert.Equal("person@example.com", email);
    }

    [Fact]
    public void WhenAccountIdIsMissingThenNoTokenIsMinted()
    {
        Assert.Null(EmailUnsubscribe.CreateToken(0, "person@example.com", Secret));
    }

    [Fact]
    public void WhenEmailIsMissingThenNoTokenIsMinted()
    {
        Assert.Null(EmailUnsubscribe.CreateToken(42, " ", Secret));
    }

    [Fact]
    public void WhenTokenHasNoAccountIdThenItIsRejected()
    {
        string emailOnly = SecureUrlPayload.Create("person@example.com", EmailUnsubscribe.Purpose, Secret);

        Assert.False(EmailUnsubscribe.TryOpenToken(emailOnly, Secret, out _, out _));
    }

    [Fact]
    public void WhenTokenHasMalformedAccountIdThenItIsRejected()
    {
        string malformed = SecureUrlPayload.Create("not-an-id|person@example.com", EmailUnsubscribe.Purpose, Secret);

        Assert.False(EmailUnsubscribe.TryOpenToken(malformed, Secret, out _, out _));
    }
}
