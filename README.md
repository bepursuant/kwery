# kwery

A small Windows service that turns `.sql` files into a web report portal. Open it in Edge on the server, pick a query, adjust its parameters, click **Run**, watch progress stream in, and read the results.

- **Localhost only.** Kestrel binds to `localhost` (127.0.0.1 and ::1); nothing is reachable from other machines.
- **Your credentials reach SQL Server.** Browsers sign in with Windows integrated authentication (Negotiate). The service impersonates that user and connects with `Integrated Security`, so SQL Server sees the caller's own domain account and applies their permissions. There are no SQL logins and no stored credentials, and the service account is never used to run a query.
- **One small project** (`src/Kwery`): three C# files and one static HTML page, using ASP.NET Core 10 (LTS) minimal APIs and `Microsoft.Data.SqlClient`.

## Query files

Each `*.sql` file in the query directory is one report; the file name (without extension) is its id.

```sql
-- name: Databases
-- description: Databases you can see, filtered by creation date and name.
DECLARE @CreatedAfter DATETIME     = DATEADD(YEAR, -50, GETDATE());
DECLARE @NameLike     VARCHAR(100) = '%';
DECLARE @Top          INT          = 100;

SELECT TOP (@Top) name, create_date FROM sys.databases
WHERE create_date >= @CreatedAfter AND name LIKE @NameLike
ORDER BY name;
```

- `-- name:` and `-- description:` comments give the title and description shown in the list (the name defaults to the file name).
- **Parameters** are the `DECLARE @Name TYPE [= default]` lines at the top of the file (comments and blank lines may sit between them). Write one `DECLARE` per line. The first line that is anything else starts the query body, and later `DECLARE`s are ordinary local variables.
- **Defaults are calculated by SQL Server.** kwery runs your DECLARE lines and reads the variables back, so a default can be an expression such as `DATEADD(DAY, -30, GETDATE())`. Because they run, defaults are evaluated as the signed-in user too.
- Supported types: `CHAR`, `VARCHAR`, `NCHAR`, `NVARCHAR` (with a length or `MAX`), `TINYINT`, `SMALLINT`, `INT`, `BIGINT`, `BIT`, `DECIMAL`/`NUMERIC(p,s)`, `MONEY`, `SMALLMONEY`, `FLOAT`, `REAL`, `DATE`, `DATETIME`, `SMALLDATETIME`, `DATETIME2`, `DATETIMEOFFSET`, `TIME`, `UNIQUEIDENTIFIER`.
- **Values are typed parameters.** The DECLARE lines are removed from the text sent to SQL Server and each value is sent as a `SqlParameter` of the declared type and size. Nothing the user types is ever concatenated into SQL. Dates and numbers are entered in invariant format (`2024-03-05 14:30:00`, `1234.5`); an empty box means NULL (an empty string for text types).
- Only the first result set is shown, up to `MaxRows` rows. `GO` batch separators are not supported.
- The directory is re-read on every request, so adding or editing a file needs no restart. Anyone who can sign in sees every query; SQL Server permissions decide what actually runs.

Three samples are in `src/Kwery/queries`: `whoami.sql` (shows which login SQL Server saw), `databases.sql` (typed parameters with calculated defaults) and `slow-demo.sql` (a `WAITFOR` to watch the progress bar).

## Configuration

`appsettings.json` next to `Kwery.exe` (any setting can also be given as an environment variable such as `Kwery__Port`):

| Setting (`Kwery:`) | Default | Meaning |
| --- | --- | --- |
| `ConnectionString` | `Server=localhost;Database=master;Integrated Security=true;TrustServerCertificate=true` | The local default SQL Server instance. For a named instance use `Server=localhost\SQLEXPRESS`. Startup fails if it contains a user name or password or lacks `Integrated Security`. |
| `QueryDirectory` | `queries` | Folder of `.sql` files. Relative paths are relative to the install folder. |
| `HistoryFile` | `history.json` | Run history, written by the service account. |
| `Port` | `5075` | Loopback port. |
| `MaxRows` | `5000` | Rows returned to the browser per run. |
| `CommandTimeoutSeconds` | `300` | SQL command timeout. |

`Database=master` is only a starting point: set it to the database your reports query, or use three-part names in the SQL. `TrustServerCertificate=true` is there so a local instance with its self-signed certificate connects; use a trusted certificate and remove it where you can.

Browse to `http://localhost:5075`. Other host names, including `127.0.0.1`, are refused (`AllowedHosts`).

## Progress and history

SQL Server does not report percent-complete for arbitrary queries, so the page streams what is known: elapsed time, rows read so far, and a progress bar measured against the query's average run time (indeterminate until it has run once). The final message carries the results.

`history.json` keeps, per query: execution count, average execution time (successful runs), the result column names, and the last 10 runs (time, user, duration, row count, error if any). Parameter values are not stored.

## Install as a Windows service

On the server, with the repository checked out and the .NET 10 SDK installed:

```powershell
dotnet publish src/Kwery -c Release -r win-x64 --self-contained -o C:\kwery
sc.exe create kwery binPath= "C:\kwery\Kwery.exe" start= auto obj= "NT AUTHORITY\NetworkService"
icacls C:\kwery /grant "NT AUTHORITY\NetworkService:(OI)(CI)M"
sc.exe description kwery "kwery SQL report portal (localhost only)"
sc.exe start kwery
```

(Without `--self-contained` the server needs the ASP.NET Core 10 runtime.) Edit `C:\kwery\appsettings.json` and the `queries` folder, then `sc.exe stop kwery` / `sc.exe start kwery` for config changes. The service account needs no SQL permissions and only needs to write `history.json`; the "Impersonate a client after authentication" right it needs is held by every account a service runs as by default. Edge signs in silently to `http://localhost` (it is in the Local intranet zone).

## If SQL Server moves to another machine

This setup assumes SQL Server runs on the same machine as kwery, where the user's token can be used directly. With a remote SQL Server the connection becomes a second hop, and Windows only forwards the user's identity with Kerberos delegation. Nothing here is configured or tested for that. Roughly: give the SQL Server service account its `MSSQLSvc/host:1433` SPN, and in Active Directory allow kwery's service account (or computer account, for NetworkService) to delegate to that SPN (constrained delegation). Expect that sign-in via `localhost` falls back to NTLM, which cannot be delegated, so plan to test that before relying on it. A failed hop shows up as `Login failed for user 'NT AUTHORITY\ANONYMOUS LOGON'`.

## Develop and test

```
dotnet test
```

The tests cover `.sql` parsing, typed parameter creation and the run-history JSON, and run on any OS. The service itself (Windows authentication, impersonation, SQL Server access) can only run on Windows.
