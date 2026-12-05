CREATE TYPE dbo.SecurityCheckReferenceList AS TABLE(
	CheckID INT NOT NULL,
	Framework NVARCHAR(50) NOT NULL,
	Reference NVARCHAR(100) NOT NULL
);
