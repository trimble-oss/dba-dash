/*
	SQL logins' password options from the SecurityConfig collection.
	is_password_blank, is_password_login_name & is_password_common are NULL where the collection couldn't read the password hash (it needs CONTROL SERVER).
	The hash isn't collected.  is_password_common: the password is in the agent's list of common passwords (WeakPasswords.cs) or a variant of the login name.
	is_password_hash_sha1: the password is hashed with SHA-1 (created before SQL 2012), not SHA-512.
	password_hash_version: 1 SHA-1, 2 SHA-512, 3 PBKDF2 (SQL 2025).  Version 3 passwords aren't tried against the list - is_password_common is NULL.
*/
CREATE TABLE SecurityCheck.SQLLogins(
    InstanceID INT NOT NULL,
    principal_id INT NOT NULL,
    name NVARCHAR(128) NOT NULL,
    is_disabled BIT NULL,
    is_policy_checked BIT NULL,
    is_expiration_checked BIT NULL,
    is_must_change BIT NULL,
    is_password_blank BIT NULL,
    is_password_login_name BIT NULL,
    is_password_common BIT NULL,
    is_password_hash_sha1 BIT NULL,
    password_hash_version TINYINT NULL,
    CONSTRAINT PK_SecurityCheck_SQLLogins PRIMARY KEY(InstanceID, principal_id),
    CONSTRAINT FK_SecurityCheck_SQLLogins_Instances FOREIGN KEY(InstanceID) REFERENCES dbo.Instances(InstanceID)
);
