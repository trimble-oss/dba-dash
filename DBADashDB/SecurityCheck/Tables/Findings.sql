/*
	What failed each security check, from SecurityCheck.Results_Upd: a login, a database, a setting...
	Item is what exclusions are matched against (SecurityCheck.Exclusions).  For something in a database it's database.name.
	IsCritical: beyond the check's critical threshold - critical whatever the check's severity.
*/
CREATE TABLE SecurityCheck.Findings(
	InstanceID INT NOT NULL,
	CheckID INT NOT NULL,
	Item NVARCHAR(400) NOT NULL,
	DatabaseName NVARCHAR(128) NULL,
	Details NVARCHAR(1000) NULL,
	IsCritical BIT NOT NULL CONSTRAINT DF_SecurityCheck_Findings_IsCritical DEFAULT(0),
	CONSTRAINT FK_SecurityCheck_Findings_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID),
	CONSTRAINT FK_SecurityCheck_Findings_Checks FOREIGN KEY(CheckID) REFERENCES SecurityCheck.Checks(CheckID)
);
GO
CREATE CLUSTERED INDEX IX_SecurityCheck_Findings_InstanceID_CheckID ON SecurityCheck.Findings(InstanceID, CheckID);
