using System.Net;
namespace Rhodes.Core.ArtifactPages;

/// <summary>
/// Serves artifacts to the chat page. A page is always served with a CSP sandbox (no allow-same-origin), so even opened
/// on its own in a tab it runs in an opaque origin: its scripts can't read Rhodes' cookies or pages, and AccessGate
/// refuses the requests it makes (see AccessGate.IsFromSandboxOrOtherSite). The chat page's iframe adds the same sandbox.
/// </summary>
public static class ArtifactEndpoints
{
    /// <summary>
    /// What an artifact page may do. No allow-same-origin (that would give it Rhodes' origin), no allow-forms,
    /// no allow-top-navigation (it can't take over the chat page).
    /// </summary>
    public const string SandboxPolicy = "sandbox allow-scripts allow-downloads allow-modals allow-pointer-lock allow-popups";

    public static void Map(WebApplication app)
    {
        app.MapGet("/artifacts", (string? conversationId, ArtifactStore artifactStore) =>
            artifactStore.List(100, conversationId).Select(artifactRecord => new
            {
                artifactRecord.Id,
                artifactRecord.Title,
                artifactRecord.Kind,
                artifactRecord.ConversationId,
                artifactRecord.LatestVersion,
                ChangedAt = artifactRecord.Versions.Count == 0 ? artifactRecord.CreatedAt : artifactRecord.Versions[^1].CreatedAt,
            }));

        app.MapGet("/artifacts/{artifactId}", (string artifactId, ArtifactStore artifactStore) =>
            artifactStore.Find(artifactId) is { } artifactRecord ? Results.Ok(artifactRecord) : Results.NotFound());

        app.MapGet("/artifacts/{artifactId}/v/{versionNumber:int}/view", (string artifactId, int versionNumber, ArtifactStore artifactStore, HttpContext httpContext) =>
        {
            if (!TryRead(artifactStore, artifactId, versionNumber, out var artifactRecord, out var versionText))
            {
                return Results.NotFound();
            }

            var headers = httpContext.Response.Headers;
            headers.ContentSecurityPolicy = SandboxPolicy;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            // A version never changes once saved.
            headers.CacheControl = "private, max-age=31536000, immutable";
            var pageText = artifactRecord.Kind == ArtifactKinds.Svg ? WrapSvg(artifactRecord.Title, versionText) : versionText;
            return Results.Text(pageText, "text/html; charset=utf-8");
        });

        app.MapGet("/artifacts/{artifactId}/v/{versionNumber:int}/source", (string artifactId, int versionNumber, bool? download, ArtifactStore artifactStore, HttpContext httpContext) =>
        {
            if (!TryRead(artifactStore, artifactId, versionNumber, out var artifactRecord, out var versionText))
            {
                return Results.NotFound();
            }

            httpContext.Response.Headers.XContentTypeOptions = "nosniff";
            if (download == true)
            {
                var extension = artifactRecord.Kind == ArtifactKinds.Svg ? ".svg" : ".html";
                var fileName = BuildFileName(artifactRecord.Title) + extension;
                return Results.File(System.Text.Encoding.UTF8.GetBytes(versionText), "application/octet-stream", fileName);
            }

            return Results.Text(versionText, "text/plain; charset=utf-8");
        });
    }

    private static bool TryRead(ArtifactStore artifactStore, string artifactId, int versionNumber, out ArtifactRecord artifactRecord, out string versionText)
    {
        artifactRecord = artifactStore.Find(artifactId)!;
        versionText = "";
        if (artifactRecord is null)
        {
            return false;
        }

        var readText = artifactStore.ReadVersion(artifactRecord, versionNumber);
        if (readText is null)
        {
            return false;
        }

        versionText = readText;
        return true;
    }

    /// <summary>
    /// An SVG artifact on a plain page, scaled to fit the frame.
    /// </summary>
    private static string WrapSvg(string title, string svgText)
    {
        return "<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\"><title>" + WebUtility.HtmlEncode(title) + "</title>" +
            "<style>html,body{margin:0;height:100%;background:#fff}body{display:flex;align-items:center;justify-content:center}" +
            "svg{max-width:100%;max-height:100%;height:auto}</style></head><body>\n" + svgText + "\n</body></html>";
    }

    private static string BuildFileName(string title)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var safeName = new string(title.Select(character => invalidCharacters.Contains(character) ? '_' : character).ToArray()).Trim();
        return safeName.Length == 0 ? "artifact" : safeName;
    }
}
