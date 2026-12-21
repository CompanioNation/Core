-- Append-only audit ledger of subscription/payment transactions (provider webhooks and
-- client IAP activation). Deliberately NOT touched by account deletion: cn_delete_profile
-- clears the payment identifiers on cn_users but never this table, so a "I paid, where's
-- my subscription?" dispute can still be answered after the account is tombstoned.
-- Every inbound provider webhook is recorded with its raw payload, including events that
-- do not match an account; subscription procedures also append their state changes here.
CREATE TABLE [dbo].[cn_webhook_events] (
	[event_id]          INT            IDENTITY (1, 1) NOT NULL,
	[provider]          NVARCHAR(50)   NOT NULL,
	[event_type]        NVARCHAR(100)  NULL,
	[provider_event_id] NVARCHAR(255)  NULL,
	[email]             NVARCHAR(512)  NULL,
	[transaction_id]    NVARCHAR(512)  NULL,
	[expiry_date]       DATETIME       NULL,
	[user_id]           INT            NULL,
	[outcome]           NVARCHAR(50)   NULL,
	[raw_payload]       NVARCHAR(MAX)  NULL,
	[date_created]      DATETIME       NOT NULL DEFAULT GETUTCDATE(),
	CONSTRAINT [PK_cn_webhook_events] PRIMARY KEY CLUSTERED ([event_id] ASC)
);
GO
