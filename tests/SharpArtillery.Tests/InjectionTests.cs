using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SharpArtillery.Models;
using SharpArtillery.Reporting;
using Xunit;

namespace SharpArtillery.Tests;

/// <summary>
/// A report carries text the run got from outside: the endpoint, phase names, error text, the method and
/// what a run file says. None of it may become markup. Two defences hold that line: the JSON blocks keep
/// the serializer's HTML-safe escaping, and the pages only ever set textContent. Both had no test, so
/// relaxing either stayed green (sharptillery f109 audit).
/// </summary>
public partial class InjectionTests
{
    private const string Payload = "</script><img src=x onerror=alert(1)>";

    [GeneratedRegex("<script", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptOpen();

    [GeneratedRegex("</script", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptClose();

    private static void AssertNoMarkupFromData(string html)
    {
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ScriptOpen().Matches(html).Count, ScriptClose().Matches(html).Count);
    }

    [Fact]
    public async Task A_report_writes_outside_text_as_data_only()
    {
        var data = new List<DataPoint>
        {
            new()
            {
                Status = HttpStatusCode.OK, HasResponse = true, PhaseName = Payload,
                ResponseTime = TimeSpan.FromMilliseconds(12), RequestTimeLine = TimeSpan.FromSeconds(0.5)
            },
            new()
            {
                Status = HttpStatusCode.InternalServerError, ErrorType = Payload, ExceptionType = Payload,
                Error = Payload, PhaseName = Payload,
                ResponseTime = TimeSpan.FromMilliseconds(3), RequestTimeLine = TimeSpan.FromSeconds(1.5)
            }
        };
        var info = new RunInfo(DateTimeOffset.Now, Payload, [new Threshold(Payload, ThresholdOp.AtMost, 1)]);
        var path = Path.Combine(Path.GetTempPath(), $"sharptillery-inject-{Guid.NewGuid():N}.html");
        try
        {
            await HtmlReport.CreateAsync(path, data, Payload, info);
            var html = await File.ReadAllTextAsync(path);

            AssertNoMarkupFromData(html);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_compare_page_writes_outside_text_as_data_only()
    {
        RunFile Run() => new()
        {
            Format = 1,
            Method = Payload,
            Thresholds = [new Threshold(Payload, ThresholdOp.AtMost, 1)],
            Summary = new RunSummary { Endpoint = Payload, Requests = 10, P99LatencyMs = 5 },
            Series = [new RunSecond { Time = 0, P99LatencyMs = 5 }]
        };
        var comparison = RunComparison.Build(Payload, Run(), Payload, Run());

        AssertNoMarkupFromData(RunComparison.Html(comparison));
    }

    // The pages build every element with createElement and set text with textContent. Any of these would
    // read a run's text as markup.
    [Theory]
    [InlineData(nameof(ReportingTemplates.Html))]
    [InlineData(nameof(ReportingTemplates.Compare))]
    [InlineData(nameof(ReportingTemplates.Charts))]
    public void The_page_code_never_parses_text_as_markup(string template)
    {
        var text = ReportHelper.Text(Enum.Parse<ReportingTemplates>(template));

        foreach (var sink in new[] { "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write" })
            Assert.DoesNotContain(sink, text, StringComparison.Ordinal);
    }
}
