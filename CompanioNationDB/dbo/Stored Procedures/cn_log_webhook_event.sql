-- Appends one row to the cn_webhook_events audit ledger. Called by the subscription
-- stored procedures for state changes and by the billing webhook entry points for every
-- inbound provider event (including events that do not match an account).
CREATE PROCEDURE [dbo].[cn_log_webhook_event]
	@provider          NVARCHAR(50),
	@event_type        NVARCHAR(100) = NULL,
	@provider_event_id NVARCHAR(255) = NULL,
	@email             NVARCHAR(512) = NULL,
	@transaction_id    NVARCHAR(512) = NULL,
	@expiry_date       DATETIME      = NULL,
	@user_id           INT           = NULL,
	@outcome           NVARCHAR(50)  = NULL,
	@raw_payload       NVARCHAR(MAX) = NULL
AS
BEGIN
	SET NOCOUNT ON;

	INSERT INTO [dbo].[cn_webhook_events]
		(provider, event_type, provider_event_id, email, transaction_id, expiry_date, user_id, outcome, raw_payload)
	VALUES
		(@provider, @event_type, @provider_event_id, @email, @transaction_id, @expiry_date, @user_id, @outcome, @raw_payload);
END
