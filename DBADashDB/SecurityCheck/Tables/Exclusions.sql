/*
	Accepted findings - an approved sysadmin, a database that needs TRUSTWORTHY...  A finding whose Item matches ItemPattern (LIKE) is shown as
	excluded, and a check whose findings are all excluded passes.  InstanceID -1 applies to every instance.
*/
CREATE TABLE SecurityCheck.Exclusions(
	ExclusionID INT IDENTITY(1,1) NOT NULL,
	InstanceID INT NOT NULL,
	CheckID INT NOT NULL,
	ItemPattern NVARCHAR(400) NOT NULL,
	Reason NVARCHAR(1000) NULL,
	CreatedBy NVARCHAR(128) NOT NULL CONSTRAINT DF_SecurityCheck_Exclusions_CreatedBy DEFAULT(SUSER_SNAME()),
	CreatedDate DATETIME2(2) NOT NULL CONSTRAINT DF_SecurityCheck_Exclusions_CreatedDate DEFAULT(SYSUTCDATETIME()),
	CONSTRAINT PK_SecurityCheck_Exclusions PRIMARY KEY(ExclusionID),
	CONSTRAINT FK_SecurityCheck_Exclusions_Checks FOREIGN KEY(CheckID) REFERENCES SecurityCheck.Checks(CheckID),
	CONSTRAINT UQ_SecurityCheck_Exclusions UNIQUE(InstanceID, CheckID, ItemPattern)
);
