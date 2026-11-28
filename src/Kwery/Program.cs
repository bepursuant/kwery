using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using Kwery;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.SqlClient;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService(o => o.ServiceName = "kwery");

var cfg = builder.Configuration.GetSection("Kwery");
var connStr = cfg["ConnectionString"] ?? throw new InvalidOperationException("Kwery:ConnectionString is required.");
var sb = new SqlConnectionStringBuilder(connStr);
if (!sb.IntegratedSecurity || sb.UserID != "" || sb.Password != "")
    throw new InvalidOperationException("Kwery:ConnectionString must use Integrated Security=true and no User ID/Password.");

string Abs(string p) => Path.GetFullPath(p, AppContext.BaseDirectory);
var queryDir = Abs(cfg["QueryDirectory"] ?? "queries");
var maxRows = cfg.GetValue("MaxRows", 5000);
var timeout = cfg.GetValue("CommandTimeoutSeconds", 300);
var history = new RunHistory(Abs(cfg["HistoryFile"] ?? "history.json"));

builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(cfg.GetValue("Port", 5075)));
builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

IEnumerable<SqlQuery> Queries() => Directory.Exists(queryDir)
    ? Directory.EnumerateFiles(queryDir, "*.sql").Order().Select(f => SqlQuery.Parse(Path.GetFileNameWithoutExtension(f), File.ReadAllText(f)))
    : [];

// Everything that touches SQL Server runs as the browser user: the Negotiate token is impersonated and the
// connection uses Integrated Security, so SQL Server sees the caller's own domain account, never the service's.
Task<T> AsUser<T>(HttpContext c, Func<Task<T>> work) => c.User.Identity is WindowsIdentity w
    ? WindowsIdentity.RunImpersonatedAsync(w.AccessToken, work)
    : throw new InvalidOperationException("kwery needs Windows authentication and only runs on Windows.");

SqlCommand Command(SqlConnection conn, string sql, IEnumerable<SqlParameter> ps)
{
    var cmd = new SqlCommand(sql, conn) { CommandTimeout = timeout };
    cmd.Parameters.AddRange([.. ps]);
    return cmd;
}

app.MapGet("/api/me", (HttpContext c) => new { name = c.User.Identity?.Name });

app.MapGet("/api/queries", () => Queries().Select(q =>
{
    var s = history.Get(q.Id);
    return new { q.Id, q.Name, q.Description, runs = s?.ExecutionCount ?? 0, averageMs = s?.AverageMs };
}));

app.MapGet("/api/queries/{id}", async (string id, HttpContext c) =>
{
    if (Queries().FirstOrDefault(q => q.Id == id) is not { } q) return Results.NotFound();
    var defaults = new Dictionary<string, string>();
    try
    {
        if (q.Params.Length > 0)
            await AsUser(c, async () =>
            {
                await using var conn = new SqlConnection(connStr);
                await conn.OpenAsync(c.RequestAborted);
                await using var r = await Command(conn, q.DefaultsScript, []).ExecuteReaderAsync(c.RequestAborted);
                if (await r.ReadAsync(c.RequestAborted))
                    for (var i = 0; i < q.Params.Length; i++) defaults[q.Params[i].Name] = SqlQuery.Display(r.GetValue(i));
                return 0;
            });
    }
    catch (Exception e) when (e is SqlException or InvalidOperationException) { return Results.Problem(e.Message); }
    return Results.Ok(new
    {
        q.Id, q.Name, q.Description,
        parameters = q.Params.Select(p => new { p.Name, p.Type, value = defaults.GetValueOrDefault(p.Name, "") }),
        stats = history.Get(id),
    });
});

// Streams newline-delimited JSON: {t:"progress"} ticks while the query runs, then one {t:"done"} or {t:"error"}.
app.MapPost("/api/queries/{id}/run", async (string id, Dictionary<string, string?> values, HttpContext c) =>
{
    if (Queries().FirstOrDefault(q => q.Id == id) is not { } q) { c.Response.StatusCode = 404; return; }
    var (res, ct) = (c.Response, c.RequestAborted);
    res.ContentType = "application/x-ndjson";
    async Task Send(object o) { await res.WriteAsync(JsonSerializer.Serialize(o) + "\n", ct); await res.Body.FlushAsync(ct); }

    var estimate = history.Get(id)?.AverageMs;
    var sw = Stopwatch.StartNew();
    long rowCount = 0;
    using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var ticker = Task.Run(async () =>
    {
        try
        {
            while (true)
            {
                await Task.Delay(500, done.Token);
                await Send(new { t = "progress", ms = sw.ElapsedMilliseconds, rows = Volatile.Read(ref rowCount), estimate });
            }
        }
        catch (Exception) { /* run finished or the browser went away */ }
    });

    string[] columns = [];
    List<object?[]> rows = [];
    var truncated = false;
    string? error = null;
    try
    {
        await AsUser(c, async () =>
        {
            var ps = q.Params.Select(p => p.ToSql(values.GetValueOrDefault(p.Name)));
            await using var conn = new SqlConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = Command(conn, q.Body, ps);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            columns = [.. Enumerable.Range(0, r.FieldCount).Select(r.GetName)];
            while (columns.Length > 0 && await r.ReadAsync(ct))
            {
                if (rows.Count >= maxRows) { truncated = true; cmd.Cancel(); break; }
                var row = new object?[columns.Length];
                r.GetValues(row);
                rows.Add([.. row.Select(v => v is DBNull ? null : v is DateTime ? SqlQuery.Display(v) : v)]);
                Volatile.Write(ref rowCount, rows.Count);
            }
            return 0;
        });
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
    catch (SqlException) when (truncated) { /* raised by our own Cancel() while closing the reader */ }
    catch (Exception e) when (e is SqlException or ArgumentException or InvalidOperationException) { error = e.Message; }
    finally { done.Cancel(); await ticker; }

    history.Record(id, new(DateTime.Now, c.User.Identity!.Name!, sw.ElapsedMilliseconds, rows.Count, error), error is null ? columns : null);
    await Send(error is null
        ? new { t = "done", ms = sw.ElapsedMilliseconds, columns, rows, truncated, maxRows }
        : new { t = "error", ms = sw.ElapsedMilliseconds, message = error });
});

app.MapFallbackToFile("index.html");
app.Run();
