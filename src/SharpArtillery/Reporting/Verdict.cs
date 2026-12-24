using System;
using System.Collections.Generic;
using System.Globalization;
using SharpArtillery.YamlConfig;

namespace SharpArtillery.Reporting;

internal enum ThresholdOp
{
    AtMost,
    AtLeast
}

/// <summary>
/// One limit from <c>settings.thresholds</c>. <see cref="Metric"/> is one of the <see cref="Thresholds"/>
/// names; an error limit is a ratio (1% is 0.01).
/// </summary>
internal sealed record Threshold(string Metric, ThresholdOp Op, double Limit);

internal static class Thresholds
{
    public const string P99 = "p99";
    public const string P90 = "p90";
    public const string Errors = "errors";
    public const string AvgRps = "avgRps";

    /// <summary>
    /// The thresholds as the report shows them (p99, p90, errors, avgRps, whatever order the file has),
    /// or why a value cannot be one. Each metric has one direction: latency and errors at most,
    /// average RPS at least.
    /// </summary>
    public static (IReadOnlyList<Threshold> Thresholds, List<string> Errors) Parse(ConfigThresholds? config)
    {
        var thresholds = new List<Threshold>();
        var errors = new List<string>();
        if (config == null) return (thresholds, errors);

        AddLatency(P99, config.P99, thresholds, errors);
        AddLatency(P90, config.P90, thresholds, errors);

        if (config.Errors is { } errorText)
        {
            var text = errorText.Trim();
            if (!text.EndsWith('%'))
            {
                errors.Add($"settings.thresholds.errors: '{errorText}' needs a percent sign, for example errors: 1%.");
            }
            // Read as a decimal: 0.7 as a double divided by 100 lands one step above 7/1000, so a run with
            // exactly 0.7% errors would be judged as over its limit. decimal has no NaN or infinity.
            else if (!decimal.TryParse(text[..^1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                         out var percent))
            {
                errors.Add($"settings.thresholds.errors: '{errorText}' is not a percent. Write it as errors: 1%.");
            }
            else if (percent is < 0 or > 100)
            {
                errors.Add($"settings.thresholds.errors: '{errorText}' must be between 0% and 100%.");
            }
            else
            {
                thresholds.Add(new Threshold(Errors, ThresholdOp.AtMost, (double)(percent / 100m)));
            }
        }

        if (config.AvgRps is { } rpsText)
        {
            if (TryNumber(rpsText, out var rps) && rps > 0)
                thresholds.Add(new Threshold(AvgRps, ThresholdOp.AtLeast, rps));
            else
                errors.Add($"settings.thresholds.avgRps: '{rpsText}' is not a rate above 0. " +
                           "Give requests per second, for example avgRps: 150.");
        }

        return (thresholds, errors);
    }

    private static void AddLatency(string metric, string? value, List<Threshold> thresholds, List<string> errors)
    {
        if (value == null) return;
        var text = value.Trim();
        if (text.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) text = text[..^2];
        if (TryNumber(text, out var ms) && ms > 0)
            thresholds.Add(new Threshold(metric, ThresholdOp.AtMost, ms));
        else
            errors.Add($"settings.thresholds.{metric}: '{value}' is not a time above 0. " +
                       $"Give milliseconds, for example {metric}: 250ms.");
    }

    // NaN and infinity parse as numbers, but no run can be judged against them.
    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value);
}

internal enum VerdictState
{
    None,
    Pass,
    Fail
}

/// <summary>
/// One threshold against the run. <see cref="Value"/> is null when the run has no such number.
/// <see cref="FirstOverSecond"/> is the first second whose own value broke the limit, for the chart's
/// marker; the verdict itself is over the whole run.
/// </summary>
internal sealed record ThresholdCheck(
    string Metric,
    ThresholdOp Op,
    double Limit,
    double? Value,
    bool Met,
    int? FirstOverSecond);

internal sealed record Verdict(VerdictState State, IReadOnlyList<ThresholdCheck> Checks)
{
    /// <summary>
    /// Judges each threshold against the whole run's number: PASS when every one is met, FAIL when one is
    /// not, no verdict without thresholds. A number the run does not have counts as not met; a run without
    /// OK requests has no latency, as its percentiles cover the OK requests only.
    /// </summary>
    public static Verdict Judge(IReadOnlyList<Threshold> thresholds, RunSummary summary,
        IReadOnlyList<RunSecond> series)
    {
        if (thresholds.Count == 0) return new Verdict(VerdictState.None, []);

        // The summary writes 0 ms percentiles when nothing succeeded; that is no latency, not a fast one.
        var hasLatency = summary.Ok is not 0;
        var checks = new List<ThresholdCheck>(thresholds.Count);
        foreach (var threshold in thresholds)
        {
            var value = threshold.Metric switch
            {
                Thresholds.P99 => hasLatency ? summary.P99LatencyMs : null,
                Thresholds.P90 => hasLatency ? summary.P90LatencyMs : null,
                Thresholds.Errors => summary.ErrorRatio,
                Thresholds.AvgRps => summary.AverageRps,
                _ => null
            };
            var met = value is { } v && (threshold.Op == ThresholdOp.AtMost ? v <= threshold.Limit : v >= threshold.Limit);
            checks.Add(new ThresholdCheck(threshold.Metric, threshold.Op, threshold.Limit, value, met,
                FirstOver(threshold, series)));
        }

        return new Verdict(checks.TrueForAll(c => c.Met) ? VerdictState.Pass : VerdictState.Fail, checks);
    }

    /// <summary>
    /// The first second whose own value is over an at-most limit. Average RPS has no per-second marker:
    /// a run's first seconds are slow to start, so a second under the rate says nothing.
    /// </summary>
    private static int? FirstOver(Threshold threshold, IReadOnlyList<RunSecond> series)
    {
        Func<RunSecond, double?>? perSecond = threshold.Metric switch
        {
            Thresholds.P99 => s => s.P99LatencyMs,
            Thresholds.P90 => s => s.P90LatencyMs,
            Thresholds.Errors => s => s.ErrorRatio,
            _ => null
        };
        if (perSecond == null) return null;

        foreach (var second in series)
        {
            if (perSecond(second) is { } v && v > threshold.Limit) return second.Time;
        }
        return null;
    }
}
