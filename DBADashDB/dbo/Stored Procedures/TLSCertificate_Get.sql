CREATE PROC dbo.TLSCertificate_Get(
	@InstanceIDs IDs READONLY
)
AS
SELECT	C.InstanceID,
		I.InstanceDisplayName,
		C.Status,
		C.StatusDescription,
		C.ValidTo,
		CASE WHEN C.IsSelfGenerated = 0 THEN C.DaysRemaining END AS DaysRemaining,
		C.Subject,
		C.Issuer,
		C.ValidFrom,
		C.Thumbprint,
		C.IsSelfGenerated,
		C.SnapshotDate,
		ISNULL(CDS.Status,3) AS SnapshotStatus
FROM dbo.TLSCertificateInfo C
JOIN dbo.Instances I ON I.InstanceID = C.InstanceID
LEFT JOIN dbo.CollectionDatesStatus CDS ON CDS.InstanceID = C.InstanceID AND CDS.Reference = 'TLSCertificate'
WHERE EXISTS(
			SELECT 1
			FROM @InstanceIDs T
			WHERE T.ID = C.InstanceID
			)
ORDER BY CASE WHEN C.Status = 3 THEN 1 ELSE 0 END,
		C.ValidTo,
		I.InstanceDisplayName