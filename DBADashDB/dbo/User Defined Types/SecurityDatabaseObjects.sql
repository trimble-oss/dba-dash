CREATE TYPE dbo.SecurityDatabaseObjects AS TABLE (
    database_id INT NOT NULL,
    object_type VARCHAR(30) NOT NULL,
    name NVARCHAR(257) COLLATE Latin1_General_BIN2 NOT NULL, /* Binary: in a case-sensitive database, Key and key are different objects */
    algorithm_desc NVARCHAR(60) NULL,
    key_length INT NULL,
    permission_set_desc NVARCHAR(60) NULL,
    expiry_date DATETIME NULL,
    pvt_key_last_backup_date DATETIME NULL,
    is_tde_encryptor BIT NULL,
    details NVARCHAR(1000) NULL,
    is_backup_encryptor BIT NULL
);
