using CompanioNation.Shared;
using CompanioNationAPI;

namespace CompanioNation.Shared.Tests;

public class SesDeliveryEventParserTests
{
    [Fact]
    public void WhenBounceIsPermanentThenRecipientIsPermanentFailure()
    {
        const string json = """
            {
              "eventType": "Bounce",
              "bounce": {
                "bounceType": "Permanent",
                "bouncedRecipients": [
                  { "emailAddress": "gone@example.com", "status": "5.1.1", "diagnosticCode": "smtp; 550 no such user" }
                ]
              }
            }
            """;

        EmailDeliveryEvent result = Assert.Single(SesDeliveryEventParser.Parse(json));

        Assert.Equal("gone@example.com", result.Recipient);
        Assert.Equal(EmailDeliveryState.PermanentFailure, result.State);
        Assert.Contains("5.1.1", result.Error);
    }

    [Fact]
    public void WhenBounceIsTransientThenRecipientIsTransientFailure()
    {
        const string json = """
            {
              "eventType": "Bounce",
              "bounce": {
                "bounceType": "Transient",
                "bouncedRecipients": [
                  { "emailAddress": "full@example.com", "status": "4.2.2" }
                ]
              }
            }
            """;

        EmailDeliveryEvent result = Assert.Single(SesDeliveryEventParser.Parse(json));

        Assert.Equal(EmailDeliveryState.TransientFailure, result.State);
    }

    [Fact]
    public void WhenDeliveryEventThenRecipientIsDelivered()
    {
        const string json = """
            {
              "eventType": "Delivery",
              "delivery": { "recipients": ["ok@example.com"] }
            }
            """;

        EmailDeliveryEvent result = Assert.Single(SesDeliveryEventParser.Parse(json));

        Assert.Equal("ok@example.com", result.Recipient);
        Assert.Equal(EmailDeliveryState.Delivered, result.State);
        Assert.Null(result.Error);
    }

    [Fact]
    public void WhenEventIsComplaintThenNothingIsRecorded()
    {
        const string json = """
            {
              "eventType": "Complaint",
              "complaint": { "complainedRecipients": [{ "emailAddress": "spam@example.com" }] }
            }
            """;

        Assert.Empty(SesDeliveryEventParser.Parse(json));
    }

    [Fact]
    public void WhenBounceIsUndeterminedThenRecipientIsTransientFailure()
    {
        const string json = """
            {
              "eventType": "Bounce",
              "bounce": {
                "bounceType": "Undetermined",
                "bouncedRecipients": [{ "emailAddress": "unknown@example.com" }]
              }
            }
            """;

        EmailDeliveryEvent result = Assert.Single(SesDeliveryEventParser.Parse(json));

        Assert.Equal(EmailDeliveryState.TransientFailure, result.State);
    }

    [Fact]
    public void WhenBounceHasMultipleRecipientsThenEachIsRecorded()
    {
        const string json = """
            {
              "eventType": "Bounce",
              "bounce": {
                "bounceType": "Permanent",
                "bouncedRecipients": [
                  { "emailAddress": "one@example.com", "status": "5.1.1" },
                  { "emailAddress": "two@example.com", "status": "5.1.1" }
                ]
              }
            }
            """;

        List<EmailDeliveryEvent> results = SesDeliveryEventParser.Parse(json);

        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r.Recipient == "one@example.com" && r.State == EmailDeliveryState.PermanentFailure);
        Assert.Contains(results, r => r.Recipient == "two@example.com" && r.State == EmailDeliveryState.PermanentFailure);
    }

    [Fact]
    public void WhenBounceHasNoRecipientsThenNothingIsRecorded()
    {
        const string json = """
            { "eventType": "Bounce", "bounce": { "bounceType": "Permanent" } }
            """;

        Assert.Empty(SesDeliveryEventParser.Parse(json));
    }

    [Fact]
    public void WhenDeliveryHasMultipleRecipientsThenEachIsRecorded()
    {
        const string json = """
            {
              "eventType": "Delivery",
              "delivery": { "recipients": ["one@example.com", "two@example.com"] }
            }
            """;

        List<EmailDeliveryEvent> results = SesDeliveryEventParser.Parse(json);

        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal(EmailDeliveryState.Delivered, r.State));
    }

    [Fact]
    public void WhenEventTypeIsUnknownThenNothingIsRecorded()
    {
        Assert.Empty(SesDeliveryEventParser.Parse("""{ "eventType": "Open" }"""));
    }
}
