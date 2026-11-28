-- name: Who am I
-- description: Shows the SQL Server login for this connection. It should be the signed-in Windows user, never the kwery service account.
SELECT SUSER_SNAME()                      AS login_name,
       ORIGINAL_LOGIN()                   AS original_login,
       CONNECTIONPROPERTY('auth_scheme')  AS auth_scheme,
       @@SERVERNAME                       AS server_name;
