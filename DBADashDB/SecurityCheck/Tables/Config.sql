/*
	Security check configuration.  InstanceID -1 is the root (all instances), and an instance row overrides it.
	Each column is inherited separately: NULL takes the root's value, then the check's default (SecurityCheck.Checks).
	- IsEnabled: a disabled check is shown as Disabled and left out of the instance's status.
	- Severity: the status of a failed check.  1 Critical, 2 Warning.
	- Threshold: for checks with a threshold (SecurityCheck.Checks.ThresholdDescription).  What's beyond it is a finding, at the check's severity.
	- CriticalThreshold: for checks with a threshold, where a finding is critical whatever the severity.  It inherits separately from Threshold.
	- Notes: why it's configured the way it is (a check disabled as the risk is accepted...).  An instance's notes are shown in place of the root's.
*/
CREATE TABLE SecurityCheck.Config(
	InstanceID INT NOT NULL,
	CheckID INT NOT NULL,
	IsEnabled BIT NULL,
	Severity TINYINT NULL,
	Threshold INT NULL,
	CriticalThreshold INT NULL,
	Notes NVARCHAR(1000) NULL,
	UpdatedBy NVARCHAR(128) NOT NULL CONSTRAINT DF_SecurityCheck_Config_UpdatedBy DEFAULT(SUSER_SNAME()),
	UpdatedDate DATETIME2(2) NOT NULL CONSTRAINT DF_SecurityCheck_Config_UpdatedDate DEFAULT(SYSUTCDATETIME()),
	CONSTRAINT PK_SecurityCheck_Config PRIMARY KEY(InstanceID, CheckID),
	CONSTRAINT FK_SecurityCheck_Config_Checks FOREIGN KEY(CheckID) REFERENCES SecurityCheck.Checks(CheckID),
	CONSTRAINT CK_SecurityCheck_Config_Severity CHECK(Severity IN(1,2))
);
