using System.Text.Json;

namespace Kwery;

public record Run(DateTime At, string User, long Ms, int Rows, string? Error);

/// <summary>Per-query summary persisted to the history JSON file: totals, average time, column names and the last 10 runs.</summary>
public record QueryStats(int ExecutionCount, int Succeeded, double AverageMs, string[] Columns, Run[] Runs);

public class RunHistory
{
    const int Keep = 10;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    readonly string path;
    readonly Lock gate = new();
    readonly Dictionary<string, QueryStats> stats = [];

    public RunHistory(string path)
    {
        this.path = path;
        if (!File.Exists(path)) return;
        try { stats = JsonSerializer.Deserialize<Dictionary<string, QueryStats>>(File.ReadAllText(path), Json) ?? []; }
        catch (JsonException) { /* unreadable history is rebuilt from the next run */ }
    }

    public QueryStats? Get(string id) { lock (gate) return stats.GetValueOrDefault(id); }

    /// <summary>Records a run. The average covers successful runs only so quick failures don't skew the progress estimate.</summary>
    public void Record(string id, Run run, string[]? columns)
    {
        lock (gate)
        {
            var s = stats.GetValueOrDefault(id) ?? new(0, 0, 0, [], []);
            var ok = run.Error is null;
            var n = s.Succeeded + (ok ? 1 : 0);
            stats[id] = s with
            {
                ExecutionCount = s.ExecutionCount + 1,
                Succeeded = n,
                AverageMs = ok ? Math.Round((s.AverageMs * s.Succeeded + run.Ms) / n, 1) : s.AverageMs,
                Columns = ok && columns is not null ? columns : s.Columns,
                Runs = [.. s.Runs.Append(run).TakeLast(Keep)],
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(stats, Json));
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }
}
