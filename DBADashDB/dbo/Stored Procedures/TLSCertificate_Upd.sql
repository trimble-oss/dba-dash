CREATE PROC dbo.TLSCertificate_Upd(
	@InstanceID INT,
	@SnapshotDate DATETIME2,
	@TLSCertificate dbo.TLSCertificate READONLY
)
AS
SET XACT_ABORT ON
SET NOCOUNT ON
BEGIN TRAN

DELETE dbo.TLSCertificate
WHERE InstanceID = @InstanceID

INSERT INTO dbo.TLSCertificate(
	InstanceID,
	SnapshotDate,
	Subject,
	Issuer,
	ValidFrom,
	ValidTo,
	Thumbprint,
	IsSelfGenerated,
	UnavailableReason
)
SELECT	@InstanceID,
		@SnapshotDate,
		Subject,
		Issuer,
		ValidFrom,
		ValidTo,
		Thumbprint,
		IsSelfGenerated,
		UnavailableReason
FROM @TLSCertificate

COMMIT TRAN

/* Log the data collection */
EXEC dbo.CollectionDates_Upd @InstanceID = @InstanceID,
		@Reference = 'TLSCertificate',
		@SnapshotDate = @SnapshotDate