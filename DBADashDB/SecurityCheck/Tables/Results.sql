/*
	Result of each security check for each instance, from SecurityCheck.Results_Upd.  Configuration (enabled, severity & exclusions) is applied when
	it's read - see SecurityCheck.CheckStatus.  Thresholds are applied here, so changing one re-evaluates the instances it applies to.
	Result: Pass, Fail (there are findings), N/A (doesn't apply to the instance), Unknown (couldn't be checked - ResultDetails says why), Manual.
	ResultDetails on a Pass or Fail is a note - databases that were skipped...
*/
CREATE TABLE SecurityCheck.Results(
	InstanceID INT NOT NULL,
	CheckID INT NOT NULL,
	Result VARCHAR(10) NOT NULL,
	ResultDetails NVARCHAR(1000) NULL,
	FindingCount INT NOT NULL,
	CONSTRAINT PK_SecurityCheck_Results PRIMARY KEY(InstanceID, CheckID),
	CONSTRAINT FK_SecurityCheck_Results_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID),
	CONSTRAINT FK_SecurityCheck_Results_Checks FOREIGN KEY(CheckID) REFERENCES SecurityCheck.Checks(CheckID),
	CONSTRAINT CK_SecurityCheck_Results_Result CHECK(Result IN('Pass','Fail','N/A','Unknown','Manual'))
);
