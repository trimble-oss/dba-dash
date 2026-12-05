/*
	When the security checks were last evaluated for each instance (SecurityCheck.Results_Upd).
	- DataDate: the latest collection date of the data the checks read at the time.  A newer collection triggers a re-evaluation.
	- EvaluatedWith: the repository version (latest DeployDate in dbo.DBVersionHistory).  An upgrade re-evaluates every instance.
	- DataChecksum: of each collection's date at the time.  A collection imported late, with a date older than DataDate, still changes it.
*/
CREATE TABLE SecurityCheck.Evaluations(
	InstanceID INT NOT NULL,
	EvaluatedDate DATETIME2(2) NOT NULL,
	DataDate DATETIME2(2) NULL,
	EvaluatedWith DATETIME NOT NULL,
	DataChecksum INT NULL,
	CONSTRAINT PK_SecurityCheck_Evaluations PRIMARY KEY(InstanceID),
	CONSTRAINT FK_SecurityCheck_Evaluations_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
);
