using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SharpArtillery.Reporting;
using SharpArtillery.YamlConfig;
using Xunit;

namespace SharpArtillery.Tests;

/// <summary>
/// The Verdict report (sharptillery f109): <c>settings.thresholds</c> in the YAML, judged over the whole
/// run, gives the report its PASS or FAIL. No thresholds gives no verdict.
/// </summary>
public sealed class ThresholdTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sharptillery-tests", Guid.NewGuid().ToString("N"));

    public ThresholdTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private (ConfigRoot? Config, List<string> Errors) Load(string thresholds)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".yaml");
        File.WriteAllText(path, $"""
            settings:
              target: "http://localhost:8080"
              thresholds:
            {thresholds}
            phases:
              - duration: 5
                vu: 2
            scenarios:
              - name: "s"
                flow:
                  - get:
                      url: "/x"
            """);
        return YamlHelper.Load(path);
    }

    private static RunSummary Summary(double p99 = 100, double p90 = 80, double errorRatio = 0, double rps = 200) =>
        new() { Requests = 1000, P99LatencyMs = p99, P90LatencyMs = p90, ErrorRatio = errorRatio, AverageRps = rps };

    private static Threshold AtMost(string metric, double limit) => new(metric, ThresholdOp.AtMost, limit);

    // ---- YAML ----

    [Fact]
    public void The_four_thresholds_are_read_in_report_order()
    {
        var (config, errors) = Load("""
                errors: 1%
                avgRps: 150
                p90: 120
                p99: 250ms
            """);

        Assert.Empty(errors);
        var (thresholds, parseErrors) = Thresholds.Parse(config!.Settings.Thresholds);
        Assert.Empty(parseErrors);
        Assert.Equal(
            [
                new Threshold("p99", ThresholdOp.AtMost, 250),
                new Threshold("p90", ThresholdOp.AtMost, 120),
                new Threshold("errors", ThresholdOp.AtMost, 0.01),
                new Threshold("avgRps", ThresholdOp.AtLeast, 150)
            ],
            thresholds);
    }

    [Fact]
    public void A_file_without_thresholds_has_none()
    {
        var path = Path.Combine(_dir, "plain.yaml");
        File.WriteAllText(path, """
            settings:
              target: "http://localhost:8080"
            phases:
              - duration: 5
                vu: 2
            scenarios:
              - name: "s"
                flow:
                  - get:
                      url: "/x"
            """);

        var (config, errors) = YamlHelper.Load(path);

        Assert.Empty(errors);
        Assert.Empty(Thresholds.Parse(config!.Settings.Thresholds).Thresholds);
    }

    [Theory]
    [InlineData("    p99: fast", "settings.thresholds.p99", "'fast'")]
    [InlineData("    p90: -5", "settings.thresholds.p90", "'-5'")]
    [InlineData("    p99: NaN", "settings.thresholds.p99", "'NaN'")]
    [InlineData("    errors: 1", "settings.thresholds.errors", "needs a percent sign")]
    [InlineData("    errors: 150%", "settings.thresholds.errors", "between 0% and 100%")]
    [InlineData("    errors: lots%", "settings.thresholds.errors", "'lots%'")]
    [InlineData("    avgRps: 0", "settings.thresholds.avgRps", "'0'")]
    [InlineData("    avgRps: many", "settings.thresholds.avgRps", "'many'")]
    // NaN and infinity parse as numbers; no run can be judged against them.
    [InlineData("    avgRps: Infinity", "settings.thresholds.avgRps", "'Infinity'")]
    [InlineData("    errors: NaN%", "settings.thresholds.errors", "'NaN%'")]
    public void A_bad_value_is_an_error_that_names_the_key_and_the_value(string line, string key, string says)
    {
        var (_, errors) = Load(line);

        var error = Assert.Single(errors);
        Assert.Contains(key, error, StringComparison.Ordinal);
        Assert.Contains(says, error, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_threshold_is_an_error_that_names_it()
    {
        var (_, errors) = Load("    p95: 200");

        var error = Assert.Single(errors);
        Assert.Contains("'p95' is not supported in settings.thresholds", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("250", 250)]
    [InlineData("250ms", 250)]
    [InlineData("250 ms", 250)]
    [InlineData("12.5", 12.5)]
    public void A_latency_limit_is_milliseconds_with_or_without_ms(string value, double expected)
    {
        var (thresholds, errors) = Thresholds.Parse(new ConfigThresholds { P99 = value });

        Assert.Empty(errors);
        Assert.Equal(expected, Assert.Single(thresholds).Limit);
    }

    // ---- verdict ----

    [Fact]
    public void No_thresholds_give_no_verdict()
    {
        var verdict = Verdict.Judge([], Summary(), []);

        Assert.Equal(VerdictState.None, verdict.State);
        Assert.Empty(verdict.Checks);
    }

    [Fact]
    public void Every_threshold_met_is_a_pass()
    {
        var verdict = Verdict.Judge(
            [AtMost("p99", 250), AtMost("p90", 120), AtMost("errors", 0.01), new("avgRps", ThresholdOp.AtLeast, 150)],
            Summary(p99: 95.9, p90: 61.1, errorRatio: 0.0027, rps: 207.5), []);

        Assert.Equal(VerdictState.Pass, verdict.State);
        Assert.All(verdict.Checks, c => Assert.True(c.Met));
        Assert.Equal(95.9, verdict.Checks[0].Value);
    }

    [Fact]
    public void One_threshold_broken_is_a_fail()
    {
        var verdict = Verdict.Judge([AtMost("p99", 250), AtMost("p90", 120)], Summary(p99: 259.2, p90: 111.3), []);

        Assert.Equal(VerdictState.Fail, verdict.State);
        Assert.False(verdict.Checks.Single(c => c.Metric == "p99").Met);
        Assert.True(verdict.Checks.Single(c => c.Metric == "p90").Met);
    }

    [Theory]
    [InlineData(250.0, true)]
    [InlineData(250.0001, false)]
    [InlineData(249.9999, true)]
    public void At_most_passes_on_the_limit_itself(double p99, bool met)
    {
        var verdict = Verdict.Judge([AtMost("p99", 250)], Summary(p99: p99), []);

        Assert.Equal(met, verdict.Checks[0].Met);
    }

    [Theory]
    [InlineData(150.0, true)]
    [InlineData(149.9999, false)]
    [InlineData(150.0001, true)]
    public void At_least_passes_on_the_limit_itself(double rps, bool met)
    {
        var verdict = Verdict.Judge([new("avgRps", ThresholdOp.AtLeast, 150)], Summary(rps: rps), []);

        Assert.Equal(met, verdict.Checks[0].Met);
    }

    // errors: 1% is the share of failed requests, not a count: 10 errors in 1000 requests is exactly 1%.
    [Theory]
    [InlineData(0.01, true)]
    [InlineData(0.0101, false)]
    public void Errors_are_judged_as_a_ratio_of_the_requests(double errorRatio, bool met)
    {
        var (thresholds, _) = Thresholds.Parse(new ConfigThresholds { Errors = "1%" });

        var verdict = Verdict.Judge(thresholds, Summary(errorRatio: errorRatio), []);

        Assert.Equal(0.01, verdict.Checks[0].Limit);
        Assert.Equal(met, verdict.Checks[0].Met);
    }

    // The verdict is over the whole run; the chart only marks the second where the per-second value first
    // went over the limit.
    [Fact]
    public void A_latency_check_names_the_first_second_over_the_limit()
    {
        RunSecond[] series =
        [
            new() { Time = 0, P99LatencyMs = 100 },
            new() { Time = 1, P99LatencyMs = 250 },
            new() { Time = 2, P99LatencyMs = 260 },
            new() { Time = 3, P99LatencyMs = 200 },
            new() { Time = 4, P99LatencyMs = 300 }
        ];

        var verdict = Verdict.Judge([AtMost("p99", 250)], Summary(p99: 255), series);

        Assert.Equal(2, verdict.Checks[0].FirstOverSecond);
    }

    [Fact]
    public void A_run_that_never_went_over_has_no_first_second()
    {
        RunSecond[] series = [new() { Time = 0, P99LatencyMs = 100, ErrorRatio = 0 }];

        var verdict = Verdict.Judge([AtMost("p99", 250), AtMost("errors", 0.01)], Summary(), series);

        Assert.All(verdict.Checks, c => Assert.Null(c.FirstOverSecond));
    }

    // A limit such as 0.7% read as a double and divided by 100 lands one ulp off 7/1000, so a run with
    // exactly 7 errors in 1000 requests was judged as broken. Every limit from 0.1% to 10.0% must pass
    // at its exact count.
    public static IEnumerable<object[]> TenthsOfAPercent() =>
        Enumerable.Range(1, 100).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(TenthsOfAPercent))]
    public void An_error_limit_is_met_at_its_exact_count(int tenths)
    {
        var limit = (tenths / 10m).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        var (thresholds, errors) = Thresholds.Parse(new ConfigThresholds { Errors = limit });
        Assert.Empty(errors);
        // As the summary computes it: errors / requests, with `tenths` errors in 1000 requests.
        var ratio = (double)tenths / 1000;

        var verdict = Verdict.Judge(thresholds, Summary(errorRatio: ratio), []);

        Assert.True(verdict.Checks[0].Met, $"{limit}: {ratio:R} against {verdict.Checks[0].Limit:R}");
    }

    // A run where every request failed has no OK latency, and its p99 read as 0 ms: 124 of 124 HTTP 500
    // with p99: 250ms showed PASS. Without OK requests the latency is missing, so it is not met.
    [Theory]
    [InlineData(124)]
    [InlineData(0)]
    public void A_run_without_ok_requests_does_not_meet_a_latency_threshold(int requests)
    {
        var summary = new RunSummary
        {
            Requests = requests, Ok = 0, ErrorRatio = requests > 0 ? 1 : 0, P99LatencyMs = 0, P90LatencyMs = 0
        };

        var verdict = Verdict.Judge([AtMost("p99", 250), AtMost("p90", 120)], summary, []);

        Assert.Equal(VerdictState.Fail, verdict.State);
        Assert.All(verdict.Checks, c =>
        {
            Assert.False(c.Met);
            Assert.Null(c.Value);
        });
    }

    // A run file without the number cannot show the threshold was met, so it counts as broken.
    [Fact]
    public void A_missing_value_is_not_met()
    {
        var verdict = Verdict.Judge([AtMost("p90", 120)], new RunSummary { Requests = 5 }, []);

        Assert.Equal(VerdictState.Fail, verdict.State);
        Assert.Null(verdict.Checks[0].Value);
    }
}
