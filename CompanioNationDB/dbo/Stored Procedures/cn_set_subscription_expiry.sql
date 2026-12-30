-- =============================================
-- Author:		CompanioNation Services
-- Create date: 2025
-- Description:	Set subscription expiry date directly by email.
--              This is used by payment provider webhooks to sync the expiry
--              date directly from provider subscription data. Never creates an
--              account: an unmatched email is recorded in the audit ledger and
--              returns rows_affected = 0.
-- =============================================
CREATE PROCEDURE [dbo].[cn_set_subscription_expiry]
	@email NVARCHAR(512),
	@expiry_date DATETIME,
	@payment_system NVARCHAR(50) = NULL
AS
BEGIN
	SET NOCOUNT ON;

	-- Capture the PREVIOUS expiry so the caller can tell a real change from a replay
	-- (payment providers retry deliveries; clients re-sync). Read before the UPDATE.
	DECLARE @previous_expiry DATETIME;
	SELECT @previous_expiry = subscription_expiry FROM cn_users WHERE email = @email AND is_deleted = 0;

	-- Update subscription expiry and optionally payment system. Expiry only advances:
	-- web providers deliver at-least-once and can deliver an older event late, and a
	-- delayed callback must never shorten a subscription the user already paid for.
	UPDATE cn_users 
	SET 
		subscription_expiry = CASE
			WHEN subscription_expiry IS NULL OR @expiry_date > subscription_expiry THEN @expiry_date
			ELSE subscription_expiry
		END,
		payment_system = COALESCE(@payment_system, payment_system)
	WHERE email = @email AND is_deleted = 0;

	DECLARE @rows_affected INT = @@ROWCOUNT;

	DECLARE @outcome NVARCHAR(50) = CASE WHEN @rows_affected > 0 THEN N'subscription_updated' ELSE N'unmatched_email' END;

	-- Append-only audit so a 'I paid, where's my subscription?' dispute survives deletion.
	-- This runs even when no account matches so unmatched payments are recorded.
	EXEC cn_log_webhook_event
		@provider = @payment_system,
		@email = @email,
		@transaction_id = NULL,
		@expiry_date = @expiry_date,
		@outcome = @outcome;

	SELECT @rows_affected AS rows_affected, @previous_expiry AS previous_expiry;
END
GO
