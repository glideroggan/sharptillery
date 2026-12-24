using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SharpArtillery.Configs;
using SharpArtillery.Models;
using SharpArtillery.Reporting;
using SharpArtillery.Tests.Stubs;
using SharpArtillery.YamlConfig;
using Xunit;

namespace SharpArtillery.Tests;

/// <summary>
/// Every run that writes a report (<c>-o name</c>) also saves <c>name.json</c> beside it, so
/// <c>compare</c> works on any past run (sharptillery f109).
/// </summary>
public sealed class RunFileTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sharptillery-tests", Guid.NewGuid().ToString("N"));

    public RunFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task RunQuietAsync(Func<Task> run)
    {
        var saved = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            await run().WaitAsync(Patience);
        }
        finally
        {
            Console.SetOut(saved);
        }
    }

    private ArtilleryConfig FlagsRun(string extension)
    {
        var flags = new ArtilleryConfig
        {
            Target = "http://stub.test/x", MaxRequests = 3, RequestTimeout = TimeSpan.FromSeconds(5)
        };
        flags.ReportSettings.Enabled = true;
        flags.ReportSettings.Name = Path.Combine(_dir, "report");
        flags.ReportSettings.Extension = extension;
        return flags;
    }

    [Theory]
    [InlineData(".html")]
    [InlineData(".csv")]
    public async Task A_run_with_a_report_saves_its_run_file_beside_it(string extension)
    {
        var stub = StubHttpHandler.Returning(HttpStatusCode.OK);
        using var factory = new StubHttpClientFactory(stub);
        var before = DateTimeOffset.Now.AddSeconds(-1);

        await RunQuietAsync(() => new MainService(NullLoggerFactory.Instance).Run(FlagsRun(extension), factory));

        Assert.True(File.Exists(Path.Combine(_dir, "report" + extension)));
        var (run, error) = RunFile.Read(Path.Combine(_dir, "report.json"));
        Assert.Null(error);
        Assert.Equal(3, run!.Summary.Requests);
        Assert.Equal("http://stub.test/x", run.Summary.Endpoint);
        Assert.Equal("GET", run.Method);
        Assert.NotEmpty(run.Series);
        Assert.Empty(run.Thresholds);
        Assert.InRange(run.StartedAt!.Value, before, DateTimeOffset.Now.AddSeconds(1));
    }

    [Fact]
    public async Task A_yaml_run_saves_its_thresholds_in_the_run_file()
    {
        var stub = StubHttpHandler.Returning(HttpStatusCode.OK);
        using var factory = new StubHttpClientFactory(stub);
        var flags = new ArtilleryConfig
        {
            RequestTimeout = TimeSpan.FromSeconds(5),
            YamlConfig = new ConfigRoot
            {
                Settings = new ConfigSettings
                {
                    Target = "http://stub.test",
                    Thresholds = new ConfigThresholds { P99 = "250ms", Errors = "1%" }
                },
                Phases = [new Phase { Name = "a", Vu = 1, Requests = 2 }],
                Scenarios = [new Scenario { Flow = [new FlowStep { Get = new RequestSpec { Url = "/x" } }] }]
            }
        };
        flags.ReportSettings.Enabled = true;
        flags.ReportSettings.Name = Path.Combine(_dir, "yaml");

        await RunQuietAsync(() => new MainService(NullLoggerFactory.Instance).Run(flags, factory));

        var (run, error) = RunFile.Read(Path.Combine(_dir, "yaml.json"));
        Assert.Null(error);
        Assert.Equal(
            [new Threshold("p99", ThresholdOp.AtMost, 250), new Threshold("errors", ThresholdOp.AtMost, 0.01)],
            run!.Thresholds);
        var html = await File.ReadAllTextAsync(Path.Combine(_dir, "yaml.html"));
        Assert.Contains("\"state\":\"pass\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_without_a_report_saves_no_run_file()
    {
        var stub = StubHttpHandler.Returning(HttpStatusCode.OK);
        using var factory = new StubHttpClientFactory(stub);
        var flags = FlagsRun(".html");
        flags.ReportSettings.Enabled = false;

        await RunQuietAsync(() => new MainService(NullLoggerFactory.Instance).Run(flags, factory));

        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task The_run_file_reads_back_as_written()
    {
        var data = new List<DataPoint>
        {
            new() { Status = HttpStatusCode.OK, HasResponse = true, ResponseTime = TimeSpan.FromMilliseconds(12),
                    RequestTimeLine = TimeSpan.FromSeconds(0.5), PhaseName = "Load" },
            new() { Status = HttpStatusCode.ServiceUnavailable, HasResponse = true,
                    ResponseTime = TimeSpan.FromMilliseconds(3), RequestTimeLine = TimeSpan.FromSeconds(1.5),
                    PhaseName = "Load" }
        };
        var startedAt = new DateTimeOffset(2026, 12, 22, 14, 2, 5, TimeSpan.FromHours(1));
        var info = new RunInfo(startedAt, "POST",
            [new Threshold("p90", ThresholdOp.AtMost, 120), new Threshold("avgRps", ThresholdOp.AtLeast, 1.5)]);
        var path = Path.Combine(_dir, "round.json");

        var (series, summary) = HtmlReport.PrepareReportData(data, "http://stub.test/x");
        await RunFile.WriteAsync(path, info, series, summary);
        var (run, error) = RunFile.Read(path);

        Assert.Null(error);
        Assert.Equal(1, run!.Format);
        Assert.Equal(startedAt, run.StartedAt);
        Assert.Equal("POST", run.Method);
        Assert.Equal(info.Thresholds, run.Thresholds);
        Assert.Equal(2, run.Summary.Requests);
        Assert.Equal(0.5, run.Summary.ErrorRatio);
        Assert.Equal(12, run.Summary.P99LatencyMs);
        Assert.Equal(2, run.Series.Count);
        Assert.Equal(12, run.Series[0].P99LatencyMs);
        Assert.Equal(1, run.Series[1].ErrorRatio);
    }

    [Fact]
    public async Task A_run_file_that_cannot_be_written_does_not_stop_the_run()
    {
        var stub = StubHttpHandler.Returning(HttpStatusCode.OK);
        using var factory = new StubHttpClientFactory(stub);
        // A folder where the run file should go: the HTML report is written, the run file cannot be.
        Directory.CreateDirectory(Path.Combine(_dir, "report.json"));

        var saved = Console.Error;
        using var errors = new StringWriter();
        Console.SetError(errors);
        try
        {
            await RunQuietAsync(() => new MainService(NullLoggerFactory.Instance).Run(FlagsRun(".html"), factory));
        }
        finally
        {
            Console.SetError(saved);
        }

        Assert.True(File.Exists(Path.Combine(_dir, "report.html")));
        Assert.Contains("report.json", errors.ToString(), StringComparison.Ordinal);
    }

    // -o appsettings would have replaced appsettings.json with the run file. A .json file that is not a run
    // file is left alone, and the run says so.
    [Fact]
    public async Task A_json_file_that_is_not_a_run_file_is_not_overwritten()
    {
        var stub = StubHttpHandler.Returning(HttpStatusCode.OK);
        using var factory = new StubHttpClientFactory(stub);
        var existing = Path.Combine(_dir, "report.json");
        const string settings = "{ \"Logging\": { \"LogLevel\": \"Warning\" } }";
        await File.WriteAllTextAsync(existing, settings);

        var saved = Console.Error;
        using var errors = new StringWriter();
        Console.SetError(errors);
        try
        {
            await RunQuietAsync(() => new MainService(NullLoggerFactory.Instance).Run(FlagsRun(".html"), factory));
        }
        finally
        {
            Console.SetError(saved);
        }

        Assert.Equal(settings, await File.ReadAllTextAsync(existing));
        Assert.True(File.Exists(Path.Combine(_dir, "report.html")));
        Assert.Contains(
            $"Run file '{existing}' not written: a file that is not a Sharptillery run file is already there",
            errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_earlier_run_file_is_replaced()
    {
        var stub = StubHttpHandler.Returning(HttpStatusCode.OK);
        using var factory = new StubHttpClientFactory(stub);
        await RunQuietAsync(() => new MainService(NullLoggerFactory.Instance).Run(FlagsRun(".html"), factory));
        var flags = FlagsRun(".html");
        flags.MaxRequests = 5;

        await RunQuietAsync(() => new MainService(NullLoggerFactory.Instance).Run(flags, factory));

        Assert.Equal(5, RunFile.Read(Path.Combine(_dir, "report.json")).Run!.Summary.Requests);
    }

    [Theory]
    [InlineData("{", "not valid JSON")]
    [InlineData("[1,2]", "not a Sharptillery run file")]
    [InlineData("{\"series\":[]}", "not a Sharptillery run file")]
    [InlineData("{\"format\":2,\"summary\":{},\"series\":[]}", "newer Sharptillery")]
    // A format that is not a number made compare crash instead of saying what the file is.
    [InlineData("{\"format\":\"9\",\"summary\":{},\"series\":[]}", "not a Sharptillery run file")]
    [InlineData("{\"format\":1.5,\"summary\":{},\"series\":[]}", "not a Sharptillery run file")]
    public void A_file_that_is_not_a_run_file_says_so(string content, string says)
    {
        var path = Path.Combine(_dir, "bad.json");
        File.WriteAllText(path, content);

        var (run, error) = RunFile.Read(path);

        Assert.Null(run);
        Assert.Contains("bad.json", error, StringComparison.Ordinal);
        Assert.Contains(says, error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_file_says_it_cannot_be_read()
    {
        var (run, error) = RunFile.Read(Path.Combine(_dir, "nope.json"));

        Assert.Null(run);
        Assert.Contains("nope.json", error, StringComparison.Ordinal);
        Assert.Contains("cannot be read", error, StringComparison.Ordinal);
    }
}
