/*
	Each instance's security status for the Summary tab, refreshed with dbo.Summary by dbo.Summary_Upd.  Kept out of dbo.Summary, which is readable by every
	app user - dbo.Summary_Get only returns it to SecurityReports members.
*/
CREATE TABLE SecurityCheck.Summary(
    InstanceID INT NOT NULL,
    SecurityStatus INT NOT NULL,
    SecurityStatusDescription NVARCHAR(500) NULL,
    CONSTRAINT PK_SecurityCheck_Summary PRIMARY KEY(InstanceID),
    CONSTRAINT FK_SecurityCheck_Summary_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
);
