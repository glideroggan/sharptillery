using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SharpArtillery.Models;
using SharpArtillery.Reporting;
using Xunit;

namespace SharpArtillery.Tests;

/// <summary>
/// The written Verdict report (sharptillery f109): the verdict banner, the run's thresholds and verdict,
/// and one set of colour tokens with light and dark values, with tile text at 4.5:1 or more.
/// </summary>
public partial class VerdictReportHtmlTests
{
    private static List<DataPoint> Data() =>
    [
        new()
        {
            Status = HttpStatusCode.OK, HasResponse = true, PhaseName = "Load",
            ResponseTime = TimeSpan.FromMilliseconds(300), RequestTimeLine = TimeSpan.FromSeconds(0.5)
        },
        new()
        {
            Status = HttpStatusCode.OK, HasResponse = true, PhaseName = "Load",
            ResponseTime = TimeSpan.FromMilliseconds(20), RequestTimeLine = TimeSpan.FromSeconds(1.5)
        }
    ];

    private static async Task<string> WriteAsync(IReadOnlyList<Threshold> thresholds)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sharptillery-verdict-{Guid.NewGuid():N}.html");
        try
        {
            var info = new RunInfo(new DateTimeOffset(2026, 12, 22, 14, 2, 0, TimeSpan.Zero), "GET", thresholds);
            await HtmlReport.CreateAsync(path, Data(), "http://stub.test/x", info);
            return await File.ReadAllTextAsync(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_report_with_a_broken_threshold_carries_the_fail_verdict_and_the_banner()
    {
        var html = await WriteAsync([new Threshold("p99", ThresholdOp.AtMost, 250)]);

        Assert.Contains("id=\"verdict\"", html, StringComparison.Ordinal);
        Assert.Contains("\"state\":\"fail\"", html, StringComparison.Ordinal);
        Assert.Contains("\"firstOverSecond\":0", html, StringComparison.Ordinal);
        // The JSON in a script block keeps the serializer's HTML-safe escaping, which writes + as \u002B.
        Assert.Contains("\"startedAt\":\"2026-12-22T14:02:00", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<#", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_report_without_thresholds_has_no_verdict()
    {
        var html = await WriteAsync([]);

        Assert.Contains("\"state\":\"none\"", html, StringComparison.Ordinal);
        Assert.Contains("NO VERDICT", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Both_themes_come_from_the_same_tokens()
    {
        var html = await WriteAsync([]);

        // Dark follows the OS through the page script, so the dark values are written once: two copies
        // drifted apart before.
        Assert.Contains("matchMedia('(prefers-color-scheme: dark)')", html, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(html, Regex.Escape(":root[data-theme=\"dark\"]")));
        Assert.Equal(2, Regex.Matches(html, "--page:").Count);
        Assert.Equal(Tokens(html, Light).Count, Tokens(html, Dark).Count);
    }

    // ---- contrast, from the tokens the report itself carries ----

    private const string Light = "light";
    private const string Dark = "dark";

    [GeneratedRegex(@"(--[a-z0-9-]+):\s*(#[0-9a-fA-F]{6})\s*;")]
    private static partial Regex Token();

    /// <summary>The colour tokens of the light <c>:root</c> block, or of the forced dark block.</summary>
    private static Dictionary<string, string> Tokens(string css, string theme)
    {
        var start = theme == Light
            ? css.IndexOf(":root {", StringComparison.Ordinal)
            : css.IndexOf(":root[data-theme=\"dark\"] {", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no {theme} token block");
        var end = css.IndexOf('}', start);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Token().Matches(css[start..end]))
            tokens[m.Groups[1].Value] = m.Groups[2].Value;
        return tokens;
    }

    private static double Luminance(string hex)
    {
        double Channel(int i)
        {
            var c = int.Parse(hex.AsSpan(1 + i * 2, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(0) + 0.7152 * Channel(1) + 0.0722 * Channel(2);
    }

    private static double Contrast(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    [Theory]
    [InlineData(Light, "--ink", "--surface-2")]   // tile value
    [InlineData(Light, "--ink-2", "--surface-2")] // tile label
    [InlineData(Light, "--pass-ink", "--pass-bg")]
    [InlineData(Light, "--fail-ink", "--fail-bg")]
    [InlineData(Light, "--none-ink", "--none-bg")]
    [InlineData(Light, "--ink-2", "--surface")]
    [InlineData(Dark, "--ink", "--surface-2")]
    [InlineData(Dark, "--ink-2", "--surface-2")]
    [InlineData(Dark, "--pass-ink", "--pass-bg")]
    [InlineData(Dark, "--fail-ink", "--fail-bg")]
    [InlineData(Dark, "--none-ink", "--none-bg")]
    [InlineData(Dark, "--ink-2", "--surface")]
    public async Task Text_tokens_reach_4_5_to_1_on_their_background(string theme, string text, string background)
    {
        var tokens = Tokens(await WriteAsync([]), theme);

        var ratio = Contrast(tokens[text], tokens[background]);

        Assert.True(ratio >= 4.5, $"{theme} {text} on {background}: {ratio:F2}:1");
    }
}
