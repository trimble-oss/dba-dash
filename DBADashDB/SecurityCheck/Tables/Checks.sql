/*
	The security health check's checks.  Seeded by the post deployment script - don't edit, configure them with SecurityCheck.Config.
	- CheckID: a number with no meaning - a new check takes the next unused one.  It never changes or gets reused, as users' configuration,
	  exclusions and references are kept by CheckID.  Checks are shown by category and name, not in CheckID order.
	- IsActive: 0 for a check that's no longer used.  It isn't evaluated or shown, but keeps its row (and number).
	- Tier: Baseline checks apply to every instance.  Enhanced checks are a higher bar (encryption everywhere) and are disabled by default.
	- IsManual: can't be checked from what's collected.  Listed with guidance, with a result of Manual (N/A status).
	- DefaultThreshold: for checks with a value to compare against.  ThresholdDescription says what it is.  What's beyond it is a finding, at the check's severity.
	- DefaultCriticalThreshold: further beyond, where a finding is critical whatever the check's severity.  NULL for no critical threshold.  Every check
	  with a threshold can be given one, so its evaluation must apply it (SecurityCheck.Results_Upd).
	- Collections: collections the check reads, comma separated.  The check is Unknown for an instance while any of them isn't enabled, hasn't run yet, or is disabled or overdue.
	- ItemDescription: what a finding's Item is - what an exclusion pattern is matched against.
*/
CREATE TABLE SecurityCheck.Checks(
	CheckID INT NOT NULL,
	CategoryID TINYINT NOT NULL,
	CheckName NVARCHAR(200) NOT NULL,
	Description NVARCHAR(2000) NOT NULL,
	Remediation NVARCHAR(2000) NULL,
	DefaultSeverity TINYINT NOT NULL,
	IsEnabledByDefault BIT NOT NULL,
	IsManual BIT NOT NULL,
	Tier VARCHAR(10) NOT NULL,
	DefaultThreshold INT NULL,
	DefaultCriticalThreshold INT NULL,
	ThresholdDescription NVARCHAR(200) NULL,
	Collections VARCHAR(200) NULL,
	ItemDescription NVARCHAR(100) NULL,
	IsActive BIT NOT NULL CONSTRAINT DF_SecurityCheck_Checks_IsActive DEFAULT(1),
	CONSTRAINT PK_SecurityCheck_Checks PRIMARY KEY(CheckID),
	CONSTRAINT FK_SecurityCheck_Checks_Categories FOREIGN KEY(CategoryID) REFERENCES SecurityCheck.Categories(CategoryID),
	CONSTRAINT CK_SecurityCheck_Checks_DefaultSeverity CHECK(DefaultSeverity IN(1,2)),
	CONSTRAINT CK_SecurityCheck_Checks_Tier CHECK(Tier IN('Baseline','Enhanced'))
);
