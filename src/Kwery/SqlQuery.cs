using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Kwery;

/// <summary>A report parsed from a .sql file: metadata comments, leading DECLARE parameters, and the query body.</summary>
public record SqlQuery(string Id, string Name, string Description, Param[] Params, string Header, string Body)
{
    static readonly Regex Meta = new(@"^\s*--\s*(name|description)\s*:\s*(.*?)\s*$", RegexOptions.IgnoreCase);
    static readonly Regex Decl = new(@"^\s*DECLARE\s+@(\w+)\s+(\w+)\s*(?:\(\s*(\w+)\s*(?:,\s*(\d+)\s*)?\))?", RegexOptions.IgnoreCase);

    /// <summary>
    /// Parameters are the DECLAREs (one per line) at the top of the file, after any comments. The first other
    /// statement starts the body, so later DECLAREs are ordinary local variables.
    /// </summary>
    public static SqlQuery Parse(string id, string sql)
    {
        var meta = new Dictionary<string, string>();
        var ps = new List<Param>();
        List<string> header = [], body = [];
        var inHeader = true;
        foreach (var line in sql.ReplaceLineEndings("\n").Split('\n'))
        {
            if (inHeader)
            {
                if (Meta.Match(line) is { Success: true } m) meta[m.Groups[1].Value.ToLowerInvariant()] = m.Groups[2].Value;
                else if (Decl.Match(line) is { Success: true } d) ps.Add(Param.From(d));
                else if (line.Trim() != "" && !line.TrimStart().StartsWith("--")) inHeader = false;
                if (inHeader) { header.Add(line); continue; }
            }
            body.Add(line);
        }
        return new(id, meta.GetValueOrDefault("name") ?? id, meta.GetValueOrDefault("description") ?? "",
            [.. ps], string.Join('\n', header), string.Join('\n', body));
    }

    /// <summary>Script that runs the DECLAREs so SQL Server itself evaluates every default, then returns them as one row.</summary>
    public string DefaultsScript => $"{Header}\nSELECT {string.Join(", ", Params.Select(p => "@" + p.Name))};";

    public static string Display(object? v) => v switch
    {
        null or DBNull => "",
        DateTime d => d.TimeOfDay == default ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };
}

public record Param(string Name, string Type, SqlDbType Db, int Size, byte Precision, byte Scale)
{
    static readonly Dictionary<string, SqlDbType> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        ["char"] = SqlDbType.Char, ["varchar"] = SqlDbType.VarChar, ["nchar"] = SqlDbType.NChar, ["nvarchar"] = SqlDbType.NVarChar,
        ["tinyint"] = SqlDbType.TinyInt, ["smallint"] = SqlDbType.SmallInt, ["int"] = SqlDbType.Int, ["bigint"] = SqlDbType.BigInt,
        ["bit"] = SqlDbType.Bit, ["decimal"] = SqlDbType.Decimal, ["numeric"] = SqlDbType.Decimal,
        ["money"] = SqlDbType.Money, ["smallmoney"] = SqlDbType.SmallMoney, ["float"] = SqlDbType.Float, ["real"] = SqlDbType.Real,
        ["date"] = SqlDbType.Date, ["datetime"] = SqlDbType.DateTime, ["smalldatetime"] = SqlDbType.SmallDateTime,
        ["datetime2"] = SqlDbType.DateTime2, ["datetimeoffset"] = SqlDbType.DateTimeOffset, ["time"] = SqlDbType.Time,
        ["uniqueidentifier"] = SqlDbType.UniqueIdentifier,
    };

    bool IsText => Db is SqlDbType.Char or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.NVarChar;

    public static Param From(Match m)
    {
        var (name, type, a, b) = (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3], m.Groups[4]);
        if (!Supported.TryGetValue(type, out var db))
            throw new NotSupportedException($"@{name}: type '{type}' is not supported. Use one of: {string.Join(", ", Supported.Keys)}.");
        var size = a.Success ? (a.Value.Equals("max", StringComparison.OrdinalIgnoreCase) ? -1 : int.Parse(a.Value)) : 1;
        var precision = db == SqlDbType.Decimal && a.Success ? byte.Parse(a.Value) : (byte)18;
        var scale = db switch
        {
            SqlDbType.Decimal => b.Success ? byte.Parse(b.Value) : (byte)0,
            SqlDbType.DateTime2 or SqlDbType.DateTimeOffset or SqlDbType.Time => a.Success ? byte.Parse(a.Value) : (byte)7,
            _ => (byte)0,
        };
        return new(name, type.ToUpperInvariant() + (a.Success ? $"({a.Value}{(b.Success ? "," + b.Value : "")})" : ""), db, size, precision, scale);
    }

    /// <summary>Parses text from the browser (invariant culture) into the declared CLR type. Empty text is NULL except for strings.</summary>
    public object Coerce(string? s)
    {
        if (s is null || (s == "" && !IsText)) return DBNull.Value;
        var inv = CultureInfo.InvariantCulture;
        try
        {
            return Db switch
            {
                SqlDbType.Char or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.NVarChar => s,
                SqlDbType.TinyInt => byte.Parse(s, inv),
                SqlDbType.SmallInt => short.Parse(s, inv),
                SqlDbType.Int => int.Parse(s, inv),
                SqlDbType.BigInt => long.Parse(s, inv),
                SqlDbType.Bit => s == "1" || (s != "0" && bool.Parse(s)),
                SqlDbType.Decimal or SqlDbType.Money or SqlDbType.SmallMoney => decimal.Parse(s, inv),
                SqlDbType.Float => double.Parse(s, inv),
                SqlDbType.Real => float.Parse(s, inv),
                SqlDbType.DateTimeOffset => DateTimeOffset.Parse(s, inv),
                SqlDbType.Time => TimeSpan.Parse(s, inv),
                SqlDbType.UniqueIdentifier => Guid.Parse(s),
                _ => DateTime.Parse(s, inv),
            };
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            throw new ArgumentException($"@{Name}: '{s}' is not a valid {Type}.");
        }
    }

    /// <summary>The value always travels as a typed parameter; it is never spliced into the SQL text.</summary>
    public SqlParameter ToSql(string? value)
    {
        var p = new SqlParameter("@" + Name, Db) { Value = Coerce(value) };
        if (IsText) p.Size = Size;
        if (Db == SqlDbType.Decimal) p.Precision = Precision;
        if (Db is SqlDbType.Decimal or SqlDbType.DateTime2 or SqlDbType.DateTimeOffset or SqlDbType.Time) p.Scale = Scale;
        return p;
    }
}
