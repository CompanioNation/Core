CREATE PROCEDURE [dbo].[cn_set_apple_subscription]
    @email NVARCHAR(255),
    @expiry_date DATETIME,
    @apple_transaction_id NVARCHAR(255),
    @payment_system NVARCHAR(50)
AS
BEGIN
    SET NOCOUNT ON;
    
    -- Validate parameters
    IF @email IS NULL OR @email = ''
        THROW 50001, 'Email is required', 1;
    
    IF @apple_transaction_id IS NULL OR @apple_transaction_id = ''
        THROW 50001, 'Apple transaction ID is required', 1;
    
    IF @payment_system IS NULL OR @payment_system = ''
        THROW 50001, 'Payment system is required', 1;
    
    -- Never create an account here. Accounts are created only by user-initiated signup/login.
    -- Capture the PREVIOUS expiry so the caller can tell a real change from a replay.
    DECLARE @previous_expiry DATETIME;
    SELECT @previous_expiry = subscription_expiry FROM cn_users WHERE email = @email AND is_deleted = 0;

    -- Update subscription expiry, payment system, and Apple transaction ID
    UPDATE cn_users 
    SET 
        subscription_expiry = @expiry_date,
        payment_system = @payment_system,
        apple_original_transaction_id = @apple_transaction_id
    WHERE email = @email AND is_deleted = 0;

    IF @@ROWCOUNT = 0
        THROW 50002, 'User not found or update failed', 1;

    -- Append-only audit so a 'I paid, where's my subscription?' dispute survives deletion.
    EXEC cn_log_webhook_event
        @provider = @payment_system,
        @email = @email,
        @transaction_id = @apple_transaction_id,
        @expiry_date = @expiry_date,
        @outcome = N'subscription_updated';
    SELECT @previous_expiry AS previous_expiry;
END