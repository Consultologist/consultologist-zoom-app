using System.Net;

namespace Consultologist.ZoomApp.Security;

/// <summary>
/// The app's own small browser pages (the panel sign-in result, a connect refusal,
/// errors), in the shared stylesheet so they follow the viewer's light or dark
/// setting like the panel, with no inline styles (the CSP allows none).
/// </summary>
public static class HtmlPage
{
    /// <summary>A page of paragraphs (HTML-encoded here), optionally with a link back to the app.</summary>
    public static string Render(IEnumerable<string> paragraphs, bool backLink = false)
    {
        var body = string.Concat(paragraphs.Select(p => $"<p>{WebUtility.HtmlEncode(p)}</p>"));
        var back = backLink ? "<p><a href=\"/\">Back</a></p>" : string.Empty;
        return "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">"
            + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + "<meta name=\"color-scheme\" content=\"light dark\">"
            + "<title>Consultologist for Zoom</title><link rel=\"stylesheet\" href=\"/app.css\"></head>"
            + $"<body><main><h1>Consultologist</h1>{body}{back}</main></body></html>";
    }
}
