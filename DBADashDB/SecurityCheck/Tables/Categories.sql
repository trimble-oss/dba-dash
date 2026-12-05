/*
	Categories of the security health check's checks.  Seeded by the post deployment script.  SortOrder is the order they're shown in.
*/
CREATE TABLE SecurityCheck.Categories(
	CategoryID TINYINT NOT NULL,
	Category NVARCHAR(50) NOT NULL,
	SortOrder TINYINT NOT NULL,
	CONSTRAINT PK_SecurityCheck_Categories PRIMARY KEY(CategoryID),
	CONSTRAINT UQ_SecurityCheck_Categories_Category UNIQUE(Category)
);
