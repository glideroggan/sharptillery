using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using SharpArtillery.Models;
using SharpArtillery.Reporting;
using Xunit;

namespace SharpArtillery.Tests;

/// <summary>
/// The Verdict report draws p50/p90/p99 per second and a latency histogram (sharptillery f109).
/// </summary>
public class ReportSeriesTests
{
    private static DataPoint Ok(double second, double latencyMs) => new()
    {
        Status = HttpStatusCode.OK, HasResponse = true,
        RequestTimeLine = TimeSpan.FromSeconds(second), ResponseTime = TimeSpan.FromMilliseconds(latencyMs)
    };

    private static DataPoint Failed(double second, double latencyMs) => new()
    {
        Status = HttpStatusCode.ServiceUnavailable, HasResponse = true,
        RequestTimeLine = TimeSpan.FromSeconds(second), ResponseTime = TimeSpan.FromMilliseconds(latencyMs)
    };

    private static JsonElement[] Series(List<DataPoint> data) =>
        JsonDocument.Parse(HtmlReport.PrepareTimeSeriesData(data)).RootElement.EnumerateArray().ToArray();

    private static JsonElement Summary(List<DataPoint> data) =>
        JsonDocument.Parse(HtmlReport.PrepareSummaryData(data, "http://stub.test/x")).RootElement;

    [Fact]
    public void Each_second_has_its_own_p50_p90_and_p99_of_the_ok_requests()
    {
        var data = new List<DataPoint>();
        // Second 0: OK latencies 1..100 ms in shuffled order, and one slow error that must not count.
        foreach (var ms in Enumerable.Range(1, 100).OrderBy(i => (i * 37) % 101))
            data.Add(Ok(0.5, ms));
        data.Add(Failed(0.9, 5000));
        // Second 1: one OK request.
        data.Add(Ok(1.2, 42));
        // Second 2: errors only.
        data.Add(Failed(2.1, 7));

        var series = Series(data);

        Assert.Equal(50, series[0].GetProperty("p50LatencyMs").GetDouble());
        Assert.Equal(90, series[0].GetProperty("p90LatencyMs").GetDouble());
        Assert.Equal(99, series[0].GetProperty("p99LatencyMs").GetDouble());
        Assert.Equal(42, series[1].GetProperty("p50LatencyMs").GetDouble());
        Assert.Equal(42, series[1].GetProperty("p99LatencyMs").GetDouble());
        Assert.Equal(0, series[2].GetProperty("p99LatencyMs").GetDouble());
    }

    [Fact]
    public void The_percentiles_of_a_second_do_not_mix_with_the_next_one()
    {
        // Results arrive out of timeline order, as the report gets them before its sort.
        var data = new List<DataPoint> { Ok(1.5, 300), Ok(0.1, 10), Ok(1.1, 200), Ok(0.7, 20) };

        var series = Series(data);

        Assert.Equal(20, series[0].GetProperty("p99LatencyMs").GetDouble());
        Assert.Equal(300, series[1].GetProperty("p99LatencyMs").GetDouble());
        Assert.Equal(200, series[1].GetProperty("p50LatencyMs").GetDouble());
    }

    [Fact]
    public void The_histogram_has_10_ms_bins_and_a_last_bin_for_400_and_over()
    {
        var data = new List<DataPoint>
        {
            Ok(0, 0), Ok(0, 9.99), Ok(0, 10), Ok(0, 395), Ok(0, 399.99), Ok(0, 400), Ok(0, 5000),
            Failed(0, 50) // errors are left out, as in the latency percentiles
        };

        var histogram = Summary(data).GetProperty("latencyHistogram");
        var counts = histogram.GetProperty("counts").EnumerateArray().Select(c => c.GetInt32()).ToArray();

        Assert.Equal(10, histogram.GetProperty("binMs").GetInt32());
        Assert.Equal(41, counts.Length);
        Assert.Equal(2, counts[0]);
        Assert.Equal(1, counts[1]);
        Assert.Equal(0, counts[5]);
        Assert.Equal(2, counts[39]);
        Assert.Equal(2, counts[40]);
        Assert.Equal(7, counts.Sum());
    }

    [Fact]
    public void An_empty_run_has_an_empty_histogram()
    {
        var counts = Summary([]).GetProperty("latencyHistogram").GetProperty("counts").EnumerateArray().ToArray();

        Assert.Equal(41, counts.Length);
        Assert.All(counts, c => Assert.Equal(0, c.GetInt32()));
    }
}
