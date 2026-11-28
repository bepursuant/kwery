using System.Data;
using System.Globalization;
using Kwery;

public class SqlQueryTests
{
    const string Sample = """
        -- name: Orders
        -- description: Orders in a period.
        DECLARE @From DATETIME = DATEADD(DAY, -30, GETDATE());
        -- a comment between declares
        DECLARE @Customer VARCHAR(50) = 'ACME';
        DECLARE @Notes NVARCHAR(MAX);
        DECLARE @Limit INT = 10;
        DECLARE @Price DECIMAL(10, 2) = 9.5;

        SET NOCOUNT ON;
        DECLARE @local INT = 1;
        SELECT * FROM Orders WHERE Customer = @Customer;
        """;

    [Fact]
    public void ParsesMetadataAndParameters()
    {
        var q = SqlQuery.Parse("orders", Sample);
        Assert.Equal("Orders", q.Name);
        Assert.Equal("Orders in a period.", q.Description);
        Assert.Equal(["From", "Customer", "Notes", "Limit", "Price"], q.Params.Select(p => p.Name));
        Assert.Equal(["DATETIME", "VARCHAR(50)", "NVARCHAR(MAX)", "INT", "DECIMAL(10,2)"], q.Params.Select(p => p.Type));
        Assert.Equal(-1, q.Params[2].Size);
        Assert.Equal((10, 2), (q.Params[4].Precision, q.Params[4].Scale));
    }

    [Fact]
    public void OnlyLeadingDeclaresAreParameters()
    {
        var q = SqlQuery.Parse("orders", Sample);
        Assert.StartsWith("SET NOCOUNT ON;", q.Body.TrimStart());
        Assert.Contains("DECLARE @local INT = 1;", q.Body);
        Assert.DoesNotContain("@Customer VARCHAR", q.Body);
        Assert.Contains("DATEADD(DAY, -30, GETDATE())", q.DefaultsScript);
        Assert.EndsWith("SELECT @From, @Customer, @Notes, @Limit, @Price;", q.DefaultsScript);
    }

    [Fact]
    public void NameFallsBackToFileName()
    {
        var q = SqlQuery.Parse("plain", "SELECT 1;");
        Assert.Equal("plain", q.Name);
        Assert.Empty(q.Params);
        Assert.Equal("SELECT 1;", q.Body);
    }

    [Fact]
    public void RejectsUnsupportedTypes() =>
        Assert.Throws<NotSupportedException>(() => SqlQuery.Parse("x", "DECLARE @a XML;\nSELECT 1;"));

    [Fact]
    public void SampleQueriesParse()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "queries");
        var files = Directory.GetFiles(dir, "*.sql");
        Assert.True(files.Length >= 3);
        foreach (var f in files)
        {
            var q = SqlQuery.Parse(Path.GetFileNameWithoutExtension(f), File.ReadAllText(f));
            Assert.NotEqual(q.Id, q.Name);
            Assert.NotEmpty(q.Description);
            Assert.NotEmpty(q.Body.Trim());
        }
    }

    [Theory]
    [InlineData("INT", "42", 42)]
    [InlineData("BIGINT", "-9000000000", -9000000000L)]
    [InlineData("BIT", "1", true)]
    [InlineData("BIT", "false", false)]
    [InlineData("VARCHAR(5)", "", "")]
    [InlineData("VARCHAR(5)", "o'; DROP TABLE x;--", "o'; DROP TABLE x;--")]
    public void CoercesValues(string type, string text, object expected)
    {
        var p = SqlQuery.Parse("t", $"DECLARE @p {type};\nSELECT 1;").Params[0];
        Assert.Equal(expected, p.Coerce(text));
    }

    [Fact]
    public void EmptyNonStringIsNull()
    {
        var p = SqlQuery.Parse("t", "DECLARE @p INT;\nSELECT 1;").Params[0];
        Assert.Equal(DBNull.Value, p.Coerce(""));
        Assert.Equal(DBNull.Value, p.Coerce(null));
    }

    [Fact]
    public void ParsesWithInvariantCultureWhateverTheServerLocale()
    {
        var old = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var ps = SqlQuery.Parse("t", "DECLARE @d DATETIME;\nDECLARE @n DECIMAL(10,2);\nSELECT 1;").Params;
            Assert.Equal(new DateTime(2024, 3, 5, 14, 30, 0), ps[0].Coerce("2024-03-05 14:30:00"));
            Assert.Equal(1234.5m, ps[1].Coerce("1234.5"));
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    [Theory]
    [InlineData("INT", "abc")]
    [InlineData("TINYINT", "300")]
    [InlineData("DATETIME", "not a date")]
    public void InvalidValuesAreRejected(string type, string text)
    {
        var p = SqlQuery.Parse("t", $"DECLARE @p {type};\nSELECT 1;").Params[0];
        Assert.Throws<ArgumentException>(() => p.Coerce(text));
    }

    [Fact]
    public void ValuesBecomeTypedSqlParameters()
    {
        var q = SqlQuery.Parse("orders", Sample);
        var sql = q.Params[1].ToSql("x' OR 1=1 --");
        Assert.Equal("@Customer", sql.ParameterName);
        Assert.Equal(SqlDbType.VarChar, sql.SqlDbType);
        Assert.Equal(50, sql.Size);
        Assert.Equal("x' OR 1=1 --", sql.Value);
        Assert.DoesNotContain("x' OR", q.Body);
    }

    [Fact]
    public void DisplayFormatsDefaults()
    {
        Assert.Equal("2024-03-05", SqlQuery.Display(new DateTime(2024, 3, 5)));
        Assert.Equal("2024-03-05 14:30:00", SqlQuery.Display(new DateTime(2024, 3, 5, 14, 30, 0)));
        Assert.Equal("1234.5", SqlQuery.Display(1234.5m));
        Assert.Equal("", SqlQuery.Display(DBNull.Value));
    }
}

public class RunHistoryTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("kwery").FullName;
    string File_ => Path.Combine(dir, "sub", "history.json");
    static Run Ok(long ms, int rows = 1) => new(DateTime.Now, "CORP\\ann", ms, rows, null);

    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public void TracksCountAverageAndColumns()
    {
        var h = new RunHistory(File_);
        h.Record("q", Ok(100), ["a", "b"]);
        h.Record("q", Ok(300), ["a", "b", "c"]);
        var s = h.Get("q")!;
        Assert.Equal(2, s.ExecutionCount);
        Assert.Equal(200, s.AverageMs);
        Assert.Equal(["a", "b", "c"], s.Columns);
    }

    [Fact]
    public void KeepsOnlyLastTenRuns()
    {
        var h = new RunHistory(File_);
        for (var i = 1; i <= 15; i++) h.Record("q", Ok(i), ["a"]);
        var s = h.Get("q")!;
        Assert.Equal(15, s.ExecutionCount);
        Assert.Equal(Enumerable.Range(6, 10).Select(i => (long)i), s.Runs.Select(r => r.Ms));
    }

    [Fact]
    public void FailuresCountButDoNotChangeAverageOrColumns()
    {
        var h = new RunHistory(File_);
        h.Record("q", Ok(100), ["a"]);
        h.Record("q", new(DateTime.Now, "CORP\\bob", 5, 0, "boom"), null);
        var s = h.Get("q")!;
        Assert.Equal(2, s.ExecutionCount);
        Assert.Equal(100, s.AverageMs);
        Assert.Equal(["a"], s.Columns);
        Assert.Equal("boom", s.Runs[^1].Error);
    }

    [Fact]
    public void PersistsToJsonAndReloads()
    {
        new RunHistory(File_).Record("q", Ok(50, 7), ["x", "y"]);
        var json = File.ReadAllText(File_);
        Assert.Contains("\"executionCount\": 1", json);
        Assert.Contains("\"columns\"", json);
        var s = new RunHistory(File_).Get("q")!;
        Assert.Equal(1, s.ExecutionCount);
        Assert.Equal(["x", "y"], s.Columns);
        Assert.Equal(7, s.Runs[0].Rows);
        Assert.Equal("CORP\\ann", s.Runs[0].User);
    }

    [Fact]
    public void CorruptFileStartsEmpty()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
        File.WriteAllText(File_, "{ not json");
        var h = new RunHistory(File_);
        Assert.Null(h.Get("q"));
        h.Record("q", Ok(1), ["a"]);
        Assert.Equal(1, new RunHistory(File_).Get("q")!.ExecutionCount);
    }
}
