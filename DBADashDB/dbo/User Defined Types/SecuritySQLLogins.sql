CREATE TYPE dbo.SecuritySQLLogins AS TABLE (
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
    password_hash_version TINYINT NULL
);
