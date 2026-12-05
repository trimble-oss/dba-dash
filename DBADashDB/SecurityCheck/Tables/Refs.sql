/*
	Users' own references for the security checks - a control in a standard or policy they're working to (Framework 'Policy', Reference 'SEC-12'...).
	A check can have any number.  They apply to every instance.  Framework can be blank.
*/
CREATE TABLE SecurityCheck.Refs(
	ReferenceID INT IDENTITY(1,1) NOT NULL,
	CheckID INT NOT NULL,
	Framework NVARCHAR(50) NOT NULL,
	Reference NVARCHAR(100) NOT NULL,
	CreatedBy NVARCHAR(128) NOT NULL CONSTRAINT DF_SecurityCheck_Refs_CreatedBy DEFAULT(SUSER_SNAME()),
	CreatedDate DATETIME2(2) NOT NULL CONSTRAINT DF_SecurityCheck_Refs_CreatedDate DEFAULT(SYSUTCDATETIME()),
	CONSTRAINT PK_SecurityCheck_Refs PRIMARY KEY(ReferenceID),
	CONSTRAINT FK_SecurityCheck_Refs_Checks FOREIGN KEY(CheckID) REFERENCES SecurityCheck.Checks(CheckID),
	CONSTRAINT UQ_SecurityCheck_Refs UNIQUE(CheckID, Framework, Reference)
);
