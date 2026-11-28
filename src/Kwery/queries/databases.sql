-- name: Databases
-- description: Databases on the server that you can see, filtered by creation date and name. Defaults are calculated by SQL Server.
DECLARE @CreatedAfter DATETIME     = DATEADD(YEAR, -50, GETDATE());
DECLARE @NameLike     VARCHAR(100) = '%';
DECLARE @Top          INT          = 100;

SELECT TOP (@Top) name, create_date, state_desc, recovery_model_desc, compatibility_level
FROM sys.databases
WHERE create_date >= @CreatedAfter AND name LIKE @NameLike
ORDER BY name;
