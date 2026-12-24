using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace SharpArtillery.Reporting;

internal enum ReportingTemplates
{
    Html,
    Compare,
    Styles,
    Charts
}
internal static class ReportHelper
{
    public static Dictionary<ReportingTemplates, string> ReportingTemplatesLocations = new()
    {
        { ReportingTemplates.Html, "SharpArtillery.Reporting.Templates.reportTemplate.html" },
        { ReportingTemplates.Compare, "SharpArtillery.Reporting.Templates.compareTemplate.html" },
        { ReportingTemplates.Styles, "SharpArtillery.Reporting.Templates.report.css" },
        { ReportingTemplates.Charts, "SharpArtillery.Reporting.Templates.charts.js" }
    };
    public static Stream? GetContentFromManifest(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceStream(resourceName);
    }

    /// <summary>The text of an embedded template.</summary>
    public static string Text(ReportingTemplates template)
    {
        using var stream = GetContentFromManifest(ReportingTemplatesLocations[template])
                           ?? throw new InvalidOperationException($"The {template} template is not in the tool.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// A page template with the shared styles and chart code put in, ready for its JSON blocks. The report
    /// and the compare page use the same tokens and charts, so light and dark look the same on both.
    /// </summary>
    public static string Page(ReportingTemplates page) =>
        Text(page)
            .Replace("<# STYLES #>", Text(ReportingTemplates.Styles))
            .Replace("<# CHARTS JS #>", Text(ReportingTemplates.Charts));
}
