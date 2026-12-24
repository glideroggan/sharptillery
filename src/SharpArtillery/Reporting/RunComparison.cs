using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SharpArtillery.Reporting;

internal enum Direction
{
    HigherIsBetter,
    LowerIsBetter,
    Neutral
}

internal enum ChangeState
{
    Better,
    Worse,
    Same,
    Changed,
    Missing
}

/// <summary>
/// One metric of two runs. <see cref="Percent"/> is null when a value is missing or a is zero (no
/// percentage from nothing). <see cref="Unit"/> says how the value is written: count, rate, ms, ratio
/// or bytes.
/// </summary>
internal sealed record MetricChange(
    string Key,
    string Label,
    string Unit,
    double? A,
    double? B,
    double? Percent,
    ChangeState State,
    ThresholdCheck? ThresholdInB);

internal sealed record CompareSide(string File, RunFile Run, Verdict Verdict);

internal sealed record Comparison(CompareSide A, CompareSide B, IReadOnlyList<MetricChange> Metrics)
{
    public int Better => Count(ChangeState.Better);
    public int Worse => Count(ChangeState.Worse);
    public int Same => Count(ChangeState.Same);
    public int Changed => Count(ChangeState.Changed);
    public int Missing => Count(ChangeState.Missing);

    private int Count(ChangeState state) => Metrics.Count(m => m.State == state);

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>
    /// The table the terminal shows: a line per run with its verdict, then a line per metric with the
    /// change and the word for it, so the meaning never rests on colour. Plain ASCII, as a console may
    /// not show other characters.
    /// </summary>
    public string TerminalText()
    {
        var width = Math.Max(A.File.Length, B.File.Length);
        var lines = new List<string>
        {
            RunLine(A, width),
            RunLine(B, width),
            "",
            Row("metric", "a", "b", "change", null)
        };
        foreach (var m in Metrics)
            lines.Add(Row(m.Label.ToLowerInvariant(), Value(m.A, m.Unit), Value(m.B, m.Unit), Change(m),
                m.State.ToString().ToLowerInvariant()));
        lines.Add("");

        var counts = $"{Better} better, {Worse} worse, {Same} same";
        if (Changed > 0) counts += $", {Changed} changed";
        if (Missing > 0) counts += $", {Missing} missing";
        lines.Add($"{counts} (under {RunComparison.SameBandPercent.ToString(Invariant)}% counts as same)");
        return string.Join(Environment.NewLine, lines);
    }

    private static string Row(string metric, string a, string b, string change, string? word) =>
        metric.PadRight(14) + a.PadLeft(10) + b.PadLeft(11) + change.PadLeft(10) + (word == null ? "" : "  " + word);

    private static string RunLine(CompareSide side, int width)
    {
        var started = side.Run.StartedAt is { } at ? at.ToString("yyyy-MM-dd HH:mm", Invariant) : "-";
        var seconds = side.Run.Summary.DurationSeconds is { } d
            ? Math.Round(d).ToString("0", Invariant) + " s"
            : "-";
        var verdict = side.Verdict.State switch
        {
            VerdictState.Pass => "PASS",
            VerdictState.Fail => "FAIL  " + string.Join(", ",
                side.Verdict.Checks.Where(c => !c.Met).Select(c => RunComparison.ThresholdLabel(c.Metric))),
            _ => "NO VERDICT"
        };
        return $"{side.File.PadRight(width)}  {started}  {seconds}  {verdict}";
    }

    private static string Value(double? value, string unit) => value is not { } v
        ? "-"
        : unit switch
        {
            "count" => v.ToString("N0", Invariant),
            "rate" => v.ToString("N1", Invariant),
            "ms" => v.ToString("N1", Invariant) + " ms",
            "ratio" => (v * 100).ToString("0.00", Invariant) + "%",
            "bytes" => v.ToString("N0", Invariant) + " B",
            _ => v.ToString(Invariant)
        };

    private static string Change(MetricChange m) => m switch
    {
        { State: ChangeState.Missing } => "n/a",
        { Percent: null } => "from 0",
        { Percent: { } p } => (p < 0 ? "-" : "+") + Math.Abs(p).ToString("0.0", Invariant) + "%"
    };
}

internal static class RunComparison
{
    /// <summary>A change smaller than this many percent counts as the same.</summary>
    public const double SameBandPercent = 2;

    private sealed record Metric(string Key, string Label, string Unit, Direction Direction,
        Func<RunSummary, double?> Value, string? Threshold);

    // The order and direction of the compare table: more requests and a higher rate are better; latency,
    // errors, 5xx and timeouts are better lower. The mean response size has no better side.
    private static readonly Metric[] Metrics =
    [
        new("requests", "Requests", "count", Direction.HigherIsBetter, s => s.Requests, null),
        new("avgRps", "Avg RPS", "rate", Direction.HigherIsBetter, s => s.AverageRps, Thresholds.AvgRps),
        new("p50", "p50", "ms", Direction.LowerIsBetter, s => s.P50LatencyMs, null),
        new("p90", "p90", "ms", Direction.LowerIsBetter, s => s.P90LatencyMs, Thresholds.P90),
        new("p95", "p95", "ms", Direction.LowerIsBetter, s => s.P95LatencyMs, null),
        new("p99", "p99", "ms", Direction.LowerIsBetter, s => s.P99LatencyMs, Thresholds.P99),
        new("maxLatency", "Max latency", "ms", Direction.LowerIsBetter, s => s.MaxLatencyMs, null),
        new("errorRate", "Error rate", "ratio", Direction.LowerIsBetter, s => s.ErrorRatio, Thresholds.Errors),
        new("status5xx", "5xx", "count", Direction.LowerIsBetter, s => s.Status5xx, null),
        new("timeouts", "Timeouts", "count", Direction.LowerIsBetter, s => s.Timeouts, null),
        new("meanSize", "Mean size", "bytes", Direction.Neutral, s => s.MeanResponseLengthBytes, null)
    ];

    /// <summary>How a threshold is named on screen.</summary>
    public static string ThresholdLabel(string metric) => metric == Thresholds.AvgRps ? "avg rps" : metric;

    /// <summary>
    /// Better, worse or the same, from a to b. Under <see cref="SameBandPercent"/> either way is the same;
    /// from zero there is no percentage, but any change still has a direction.
    /// </summary>
    public static ChangeState Judge(double? a, double? b, Direction direction, out double? percent)
    {
        percent = null;
        if (a is not { } before || b is not { } after) return ChangeState.Missing;

        if (before == 0)
        {
            if (after == 0)
            {
                percent = 0;
                return ChangeState.Same;
            }
        }
        else
        {
            percent = (after - before) / Math.Abs(before) * 100;
            if (Math.Abs(percent.Value) < SameBandPercent) return ChangeState.Same;
        }

        var up = after > before;
        return direction switch
        {
            Direction.HigherIsBetter => up ? ChangeState.Better : ChangeState.Worse,
            Direction.LowerIsBetter => up ? ChangeState.Worse : ChangeState.Better,
            _ => ChangeState.Changed
        };
    }

    public static Comparison Build(string aFile, RunFile a, string bFile, RunFile b)
    {
        var aSide = new CompareSide(aFile, a, Verdict.Judge(a.Thresholds, a.Summary, a.Series));
        var bSide = new CompareSide(bFile, b, Verdict.Judge(b.Thresholds, b.Summary, b.Series));
        var changes = Metrics.Select(m =>
        {
            var (before, after) = (m.Value(a.Summary), m.Value(b.Summary));
            var state = Judge(before, after, m.Direction, out var percent);
            var check = m.Threshold == null ? null : bSide.Verdict.Checks.FirstOrDefault(c => c.Metric == m.Threshold);
            return new MetricChange(m.Key, m.Label, m.Unit, before, after, percent, state, check);
        }).ToList();
        return new Comparison(aSide, bSide, changes);
    }

    /// <summary>
    /// <c>sharptillery compare a.json b.json [-o name]</c>: prints the table, and with <c>-o</c> writes the
    /// compare page as <c>name.html</c>. Returns the exit code: 1 when a file cannot be read or written.
    /// </summary>
    public static int Run(string aPath, string bPath, string? output)
    {
        var (a, aError) = RunFile.Read(aPath);
        var (b, bError) = RunFile.Read(bPath);
        if (aError != null) Console.Error.WriteLine(aError);
        if (bError != null) Console.Error.WriteLine(bError);
        if (a == null || b == null) return 1;

        var comparison = Build(Path.GetFileName(aPath), a, Path.GetFileName(bPath), b);
        Console.Out.WriteLine(comparison.TerminalText());

        if (string.IsNullOrEmpty(output))
        {
            Console.Out.WriteLine("Add -o <name> to write the compare page as <name>.html.");
            return 0;
        }

        var page = output + ".html";
        try
        {
            File.WriteAllText(page, Html(comparison));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException)
        {
            Console.Error.WriteLine($"Compare page '{page}' could not be written: {e.Message}");
            return 1;
        }
        Console.Out.WriteLine($"Compare page saved: {page}");
        return 0;
    }

    /// <summary>The compare page: the shared template, drawn from one JSON block.</summary>
    internal static string Html(Comparison comparison)
    {
        static object Side(CompareSide side) => new
        {
            side.File,
            side.Run.Summary.Endpoint,
            side.Run.Method,
            side.Run.StartedAt,
            side.Run.Summary.DurationSeconds,
            side.Verdict,
            Series = side.Run.Series.Select(s => new { s.Time, s.P99LatencyMs })
        };

        var data = new
        {
            comparison.B.Run.Summary.Endpoint,
            comparison.B.Run.Method,
            SameBandPercent,
            A = Side(comparison.A),
            B = Side(comparison.B),
            comparison.Metrics,
            comparison.Better,
            comparison.Worse,
            comparison.Same,
            comparison.Changed,
            comparison.Missing
        };
        return ReportHelper.Page(ReportingTemplates.Compare)
            .Replace("<# PUT COMPARE HERE #>", JsonSerializer.Serialize(data, RunFile.JsonOptions));
    }
}
