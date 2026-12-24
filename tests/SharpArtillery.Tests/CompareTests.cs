using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using SharpArtillery.Reporting;
using Xunit;

namespace SharpArtillery.Tests;

/// <summary>
/// <c>sharptillery compare a.json b.json</c> prints and renders the change per metric between two runs
/// (sharptillery f109). Under 2% counts as the same; better or worse follows each metric's direction.
/// </summary>
public sealed class CompareTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sharptillery-tests", Guid.NewGuid().ToString("N"));

    public CompareTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static RunFile Run(RunSummary summary, IReadOnlyList<Threshold>? thresholds = null, int startMinute = 2) => new()
    {
        Format = 1,
        StartedAt = new DateTimeOffset(2026, 12, 22, 14, startMinute, 0, TimeSpan.FromHours(1)),
        Method = "GET",
        Thresholds = thresholds ?? [],
        Summary = summary,
        Series = [new RunSecond { Time = 0, P99LatencyMs = summary.P99LatencyMs }]
    };

    private static RunSummary Before() => new()
    {
        Endpoint = "http://localhost:8080/Test/get", Requests = 12450, AverageRps = 207.5, P50LatencyMs = 38.0,
        P90LatencyMs = 61.1, P95LatencyMs = 70.6, P99LatencyMs = 95.9, MaxLatencyMs = 303.7, ErrorRatio = 0.0027,
        Status5xx = 20, Timeouts = 2, MeanResponseLengthBytes = 560, DurationSeconds = 59.9
    };

    private static RunSummary After() => Before() with
    {
        Requests = 13269, AverageRps = 221.2, P50LatencyMs = 44.1, P90LatencyMs = 111.3, P95LatencyMs = 152.3,
        P99LatencyMs = 259.2, MaxLatencyMs = 809.8, ErrorRatio = 0.0166, Status5xx = 211, Timeouts = 0
    };

    private static readonly Threshold[] MockThresholds =
    [
        new("p99", ThresholdOp.AtMost, 250), new("p90", ThresholdOp.AtMost, 120),
        new("errors", ThresholdOp.AtMost, 0.01), new("avgRps", ThresholdOp.AtLeast, 150)
    ];

    // ---- the 2% band and the direction of each metric ----

    [Theory]
    [InlineData(100.0, 101.9, nameof(Direction.LowerIsBetter), nameof(ChangeState.Same))]
    [InlineData(100.0, 98.1, nameof(Direction.LowerIsBetter), nameof(ChangeState.Same))]
    [InlineData(100.0, 102.0, nameof(Direction.LowerIsBetter), nameof(ChangeState.Worse))]
    [InlineData(100.0, 98.0, nameof(Direction.LowerIsBetter), nameof(ChangeState.Better))]
    [InlineData(100.0, 102.0, nameof(Direction.HigherIsBetter), nameof(ChangeState.Better))]
    [InlineData(100.0, 97.0, nameof(Direction.HigherIsBetter), nameof(ChangeState.Worse))]
    [InlineData(100.0, 101.0, nameof(Direction.HigherIsBetter), nameof(ChangeState.Same))]
    [InlineData(100.0, 120.0, nameof(Direction.Neutral), nameof(ChangeState.Changed))]
    [InlineData(100.0, 101.0, nameof(Direction.Neutral), nameof(ChangeState.Same))]
    public void A_change_under_2_percent_is_the_same_and_the_rest_follows_the_direction(
        double a, double b, string direction, string expected)
    {
        var state = RunComparison.Judge(a, b, Enum.Parse<Direction>(direction), out var percent);

        Assert.Equal(Enum.Parse<ChangeState>(expected), state);
        Assert.Equal((b - a) / a * 100, percent!.Value, 9);
    }

    [Fact]
    public void Zero_to_zero_is_the_same()
    {
        Assert.Equal(ChangeState.Same, RunComparison.Judge(0, 0, Direction.LowerIsBetter, out var percent));
        Assert.Equal(0, percent);
    }

    // There is no percentage from zero, but more 5xx than none is still worse.
    [Theory]
    [InlineData(nameof(Direction.LowerIsBetter), nameof(ChangeState.Worse))]
    [InlineData(nameof(Direction.HigherIsBetter), nameof(ChangeState.Better))]
    [InlineData(nameof(Direction.Neutral), nameof(ChangeState.Changed))]
    public void From_zero_has_no_percentage_but_keeps_the_direction(string direction, string expected)
    {
        Assert.Equal(Enum.Parse<ChangeState>(expected), RunComparison.Judge(0, 5, Enum.Parse<Direction>(direction), out var percent));
        Assert.Null(percent);
    }

    [Theory]
    [InlineData(null, 5.0)]
    [InlineData(5.0, null)]
    [InlineData(null, null)]
    public void A_value_missing_in_one_file_is_missing(double? a, double? b)
    {
        Assert.Equal(ChangeState.Missing, RunComparison.Judge(a, b, Direction.LowerIsBetter, out var percent));
        Assert.Null(percent);
    }

    // ---- the metrics of two runs ----

    [Fact]
    public void The_mock_runs_give_3_better_7_worse_1_same()
    {
        var comparison = RunComparison.Build("a.json", Run(Before(), MockThresholds), "b.json",
            Run(After(), MockThresholds, 19));

        Assert.Equal(3, comparison.Better);
        Assert.Equal(7, comparison.Worse);
        Assert.Equal(1, comparison.Same);
        var byKey = comparison.Metrics.ToDictionary(m => m.Key);
        Assert.Equal(ChangeState.Better, byKey["requests"].State);
        Assert.Equal(ChangeState.Better, byKey["avgRps"].State);
        Assert.Equal(ChangeState.Worse, byKey["p99"].State);
        Assert.Equal(170.3, byKey["p99"].Percent!.Value, 1);
        Assert.Equal(ChangeState.Better, byKey["timeouts"].State);
        Assert.Equal(ChangeState.Same, byKey["meanSize"].State);
        Assert.Equal(ChangeState.Worse, byKey["errorRate"].State);
    }

    [Fact]
    public void Each_run_has_its_own_verdict_and_the_thresholds_of_b_sit_beside_the_metrics()
    {
        var comparison = RunComparison.Build("a.json", Run(Before(), MockThresholds), "b.json",
            Run(After(), MockThresholds, 19));

        Assert.Equal(VerdictState.Pass, comparison.A.Verdict.State);
        Assert.Equal(VerdictState.Fail, comparison.B.Verdict.State);
        var byKey = comparison.Metrics.ToDictionary(m => m.Key);
        Assert.False(byKey["p99"].ThresholdInB!.Met);
        Assert.True(byKey["p90"].ThresholdInB!.Met);
        Assert.False(byKey["errorRate"].ThresholdInB!.Met);
        Assert.Null(byKey["p50"].ThresholdInB);
    }

    [Fact]
    public void A_metric_one_file_lacks_is_missing_and_not_counted()
    {
        var comparison = RunComparison.Build("a.json", Run(Before()), "b.json",
            Run(After() with { P95LatencyMs = null }));

        var p95 = comparison.Metrics.Single(m => m.Key == "p95");
        Assert.Equal(ChangeState.Missing, p95.State);
        Assert.Null(p95.B);
        Assert.Equal(1, comparison.Missing);
        Assert.Equal(comparison.Metrics.Count,
            comparison.Better + comparison.Worse + comparison.Same + comparison.Changed + comparison.Missing);
    }

    // ---- what the terminal shows ----

    [Fact]
    public void The_terminal_table_matches_the_mock()
    {
        var comparison = RunComparison.Build("a.json", Run(Before(), MockThresholds), "b.json",
            Run(After(), MockThresholds, 19));

        var lines = comparison.TerminalText().Split(Environment.NewLine);

        Assert.Equal("a.json  2026-12-22 14:02  60 s  PASS", lines[0]);
        Assert.Equal("b.json  2026-12-22 14:19  60 s  FAIL  p99, errors", lines[1]);
        Assert.Contains("metric                 a          b    change", lines);
        Assert.Contains("requests          12,450     13,269     +6.6%  better", lines);
        Assert.Contains("p99              95.9 ms   259.2 ms   +170.3%  worse", lines);
        Assert.Contains("error rate         0.27%      1.66%   +514.8%  worse", lines);
        Assert.Contains("timeouts               2          0   -100.0%  better", lines);
        Assert.Contains("mean size          560 B      560 B     +0.0%  same", lines);
        Assert.Contains("3 better, 7 worse, 1 same (under 2% counts as same)", lines);
    }

    [Fact]
    public void A_missing_metric_shows_a_dash_in_the_terminal()
    {
        var comparison = RunComparison.Build("a.json", Run(Before()), "b.json",
            Run(After() with { P95LatencyMs = null }));

        Assert.Contains("p95              70.6 ms          -       n/a  missing",
            comparison.TerminalText().Split(Environment.NewLine));
    }

    // ---- the command ----

    private string WriteRun(string name, RunFile run)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, JsonSerializer.Serialize(run, RunFile.JsonOptions));
        return path;
    }

    private static (int Exit, string Out, string Err) Invoke(params string[] args)
    {
        using var host = new HostBuilder().Build();
        var root = CommandLineParser.BuildRootCommand(host);
        var savedOut = Console.Out;
        var savedErr = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exit = root.Parse(args).Invoke();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(savedOut);
            Console.SetError(savedErr);
        }
    }

    [Fact]
    public void Compare_prints_the_table_and_writes_the_page_with_o()
    {
        var a = WriteRun("a.json", Run(Before(), MockThresholds));
        var b = WriteRun("b.json", Run(After(), MockThresholds, 19));
        var output = Path.Combine(_dir, "cmp");

        var (exit, stdout, stderr) = Invoke("compare", a, b, "-o", output);

        Assert.True(exit == 0, stderr);
        Assert.Contains("3 better, 7 worse, 1 same", stdout, StringComparison.Ordinal);
        var html = File.ReadAllText(output + ".html");
        Assert.DoesNotContain("<#", html, StringComparison.Ordinal);
        Assert.Contains("\"better\":3", html, StringComparison.Ordinal);
        Assert.Contains("prefers-color-scheme: dark", html, StringComparison.Ordinal);
        // The page leaves the terminal block out.
        Assert.DoesNotContain("under 2% counts as same)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_without_o_prints_only()
    {
        var a = WriteRun("a.json", Run(Before()));
        var b = WriteRun("b.json", Run(After()));

        var (exit, stdout, _) = Invoke("compare", a, b);

        Assert.Equal(0, exit);
        Assert.Contains("metric", stdout, StringComparison.Ordinal);
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public void Compare_with_a_file_that_is_not_a_run_fails_and_names_it()
    {
        var a = WriteRun("a.json", Run(Before()));
        var bad = Path.Combine(_dir, "notes.json");
        File.WriteAllText(bad, "{ not json");

        var (exit, _, stderr) = Invoke("compare", a, bad);

        Assert.NotEqual(0, exit);
        Assert.Contains("notes.json", stderr, StringComparison.Ordinal);
    }

    // The page header showed b's endpoint only, so a run of another endpoint passed for the same one.
    [Fact]
    public void The_compare_page_has_the_endpoint_of_each_run()
    {
        var a = Run(Before() with { Endpoint = "http://localhost:8080/old" });
        var b = Run(Before() with { Endpoint = "http://localhost:8080/new" });

        var html = RunComparison.Html(RunComparison.Build("a.json", a, "b.json", b));

        Assert.Contains("http://localhost:8080/old", html, StringComparison.Ordinal);
        Assert.Contains("http://localhost:8080/new", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_needs_two_files()
    {
        var a = WriteRun("a.json", Run(Before()));

        var (exit, _, _) = Invoke("compare", a);

        Assert.NotEqual(0, exit);
    }
}
