/*	Who can use the web app: the access profiles as they were after each change, the last of which is in use.  Kept in a schema of its own as
	the App and AppReadOnly roles can read or change what is in dbo, and could otherwise give themselves access.

	The profiles are checked by the web app, which is the only thing that writes them, and are always changed as a whole. */
CREATE TABLE Web.AccessVersion(
	VersionID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AccessVersion PRIMARY KEY,
	Profiles NVARCHAR(MAX) NOT NULL CONSTRAINT CK_AccessVersion_Profiles CHECK(ISJSON(Profiles) = 1),
	Change NVARCHAR(1000) NOT NULL, /* What was changed, to show people */
	ChangedBy NVARCHAR(256) NOT NULL, /* Who was signed in to the web app */
	ChangedDate DATETIME2(3) NOT NULL CONSTRAINT DF_AccessVersion_ChangedDate DEFAULT(SYSUTCDATETIME())
)
