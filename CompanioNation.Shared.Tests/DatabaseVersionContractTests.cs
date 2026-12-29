using CompanioNation.Shared;

namespace CompanioNation.Shared.Tests;

public class DatabaseVersionContractTests
{
    [Fact]
    public void WhenNoGlobalDatabaseFloorIsDeclaredThenThereIsNoHandBumpedConstant()
    {
        // Pins the design decision: the database contract is per METHOD (RequiresDatabaseUpdate),
        // so there must be no absolute floor literal to hand-bump every release. Reintroducing
        // one silently breaks rollback (build N against schema N+1).
        Assert.Null(typeof(HubContract).GetField("MinimumDatabaseVersion"));
    }

    [Fact]
    public void DatabaseUpdateInProgressIsUniqueAcrossErrorCodes()
    {
        var values = typeof(ErrorCodes).GetFields()
            .Where(f => f.IsLiteral && f.FieldType == typeof(int))
            .Select(f => (int)f.GetRawConstantValue()!)
            .ToList();

        Assert.Equal(1, values.Count(v => v == ErrorCodes.DatabaseUpdateInProgress));
    }

    [Fact]
    public void DatabaseUpdateInProgressIsASoftOutcomeAndNeverEmailed()
    {
        // A promotion is a deliberate transient, not breakage: it must never reach the
        // budgeted error-email pipeline.
        Assert.True(ErrorCodes.IsSoftAuthOutcome(ErrorCodes.DatabaseUpdateInProgress));
    }

    [Fact]
    public void DatabaseUpdateInProgressSitsOutsideTheSubscriptionUpsellRange()
    {
        // 200000-200003 shows the subscription upsell; the transient DB notice must not.
        Assert.True(ErrorCodes.DatabaseUpdateInProgress > 300000);
        Assert.NotEqual(ErrorCodes.SubscriptionRequired, ErrorCodes.DatabaseUpdateInProgress);
    }

    [Fact]
    public void AdminPhotoScanFloorIsAtLeastAsNewAsTheAccountSafetyFloor()
    {
        // The admin image-scan procs ship after the account-safety release; pin that the
        // floor declared for them is not older, so a gated method can never run against a
        // schema that has neither feature.
        Assert.False(ClientVersion.IsOlderThan(
            CompanioNationAPI.DatabaseUpdateState.AdminPhotoScanMinimumSchemaVersion,
            CompanioNationAPI.DatabaseUpdateState.AccountSafetyMinimumSchemaVersion));
    }

    [Fact]
    public void BrowseNearbyFloorIsAtLeastAsNewAsTheAdminPhotoScanFloor()
    {
        // The SEO nearby-fallback proc ships after the admin image-scan release; its floor
        // must not be older or a gated browse page could run against a schema that lacks it.
        Assert.False(ClientVersion.IsOlderThan(
            CompanioNationAPI.DatabaseUpdateState.BrowseNearbyMinimumSchemaVersion,
            CompanioNationAPI.DatabaseUpdateState.AdminPhotoScanMinimumSchemaVersion));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task NoDatabaseFloorDoesNotRequireAReadableSchema(string? minimum)
    {
        var previousVersion = CompanioNationAPI.DatabaseUpdateState.CurrentVersion;
        try
        {
            CompanioNationAPI.DatabaseUpdateState.SetCurrentVersion(null);
            var hub = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CompanioNationAPI.CompanioNationHub));
            var gate = typeof(CompanioNationAPI.CompanioNationHub).GetMethod("RequiresDatabaseUpdate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var result = (Task<bool>)gate.Invoke(hub, new object?[] { minimum })!;
            Assert.False(await result);
        }
        finally
        {
            CompanioNationAPI.DatabaseUpdateState.SetCurrentVersion(previousVersion);
        }
    }
}
