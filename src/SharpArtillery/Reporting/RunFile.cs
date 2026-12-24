using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace SharpArtillery.Reporting;

/// <summary>What a report knows about its run besides the results.</summary>
internal sealed record RunInfo(DateTimeOffset StartedAt, string? Method, IReadOnlyList<Threshold> Thresholds);

/// <summary>The summary numbers of a run file. A file may lack any of them, so all are optional.</summary>
internal sealed record RunSummary
{
    public string? Endpoint { get; init; }
    public double? Requests { get; init; }
    public double? Ok { get; init; }
    public double? ErrorRatio { get; init; }
    public double? Timeouts { get; init; }
    public double? Status5xx { get; init; }
    public double? MeanResponseLengthBytes { get; init; }
    public double? DurationSeconds { get; init; }
    public double? AverageRps { get; init; }
    public double? MaxLatencyMs { get; init; }
    public double? P50LatencyMs { get; init; }
    public double? P90LatencyMs { get; init; }
    public double? P95LatencyMs { get; init; }
    public double? P99LatencyMs { get; init; }
}

/// <summary>One second of a run file's series.</summary>
internal sealed record RunSecond
{
    public int Time { get; init; }
    public double? Rps { get; init; }
    public double? ErrorRatio { get; init; }
    public double? P50LatencyMs { get; init; }
    public double? P90LatencyMs { get; init; }
    public double? P99LatencyMs { get; init; }
}

/// <summary>
/// <c>name.json</c>, saved beside every report: the run's summary, series, thresholds and start, so
/// <c>compare</c> works on any past run.
/// </summary>
internal sealed record RunFile
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public int? Format { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public string? Method { get; init; }
    public IReadOnlyList<Threshold> Thresholds { get; init; } = [];
    public RunSummary Summary { get; init; } = new();
    public IReadOnlyList<RunSecond> Series { get; init; } = [];

    /// <summary>The file layout this build writes; a file with a higher number is refused.</summary>
    public const int CurrentFormat = 1;

    /// <summary>The run file that goes with the report named <paramref name="reportName"/> (the -o name).</summary>
    public static string PathFor(string reportName) => reportName + ".json";

    /// <summary>
    /// Writes the run file from the report's own series and summary, so both show the same numbers.
    /// </summary>
    public static async Task WriteAsync(string path, RunInfo info, string seriesJson, string summaryJson)
    {
        await using var file = File.Create(path);
        await using var writer = new Utf8JsonWriter(file);
        writer.WriteStartObject();
        writer.WriteNumber("format", CurrentFormat);
        writer.WriteString("startedAt", info.StartedAt);
        if (info.Method != null) writer.WriteString("method", info.Method);
        writer.WritePropertyName("thresholds");
        JsonSerializer.Serialize(writer, info.Thresholds, JsonOptions);
        writer.WritePropertyName("summary");
        writer.WriteRawValue(summaryJson);
        writer.WritePropertyName("series");
        writer.WriteRawValue(seriesJson);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads a run file, or says why it is not one: a file that cannot be read, is not JSON, has no summary,
    /// or comes from a newer layout.
    /// </summary>
    public static (RunFile? Run, string? Error) Read(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException)
        {
            return (null, $"Run file '{path}' cannot be read: {e.Message}");
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
            {
                return (null, $"'{path}' is not a Sharptillery run file: it has no summary. " +
                              "Give the .json file a run with -o saves beside its report.");
            }

            if (root.TryGetProperty("format", out var format) &&
                (format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out _)))
            {
                return (null, $"'{path}' is not a Sharptillery run file: its format is not a whole number.");
            }

            if (root.TryGetProperty("format", out format) && format.GetInt32() is var number &&
                number > CurrentFormat)
            {
                return (null, $"'{path}' was written by a newer Sharptillery (format {number}). " +
                              "Update the tool to compare it.");
            }

            RunFile run;
            try
            {
                run = root.Deserialize<RunFile>(JsonOptions)!;
            }
            catch (JsonException e)
            {
                return (null, $"'{path}' is not a Sharptillery run file: {e.Message}");
            }

            // An explicit null in the file reads as "none", as a missing key does.
            return (run with { Thresholds = run.Thresholds ?? [], Series = run.Series ?? [] }, null);
        }
        catch (JsonException e)
        {
            return (null, $"'{path}' is not valid JSON: {e.Message}");
        }
    }
}
