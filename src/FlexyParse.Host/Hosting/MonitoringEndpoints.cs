using System.Security.Cryptography;
using System.Text;

namespace FlexyParse.Hosting;

internal static class MonitoringEndpoints
{
    public static void Map(WebApplication app)
    {
        var password = app.Configuration["FlexyParse:Monitoring:Password"];
        if (string.IsNullOrWhiteSpace(password)) return;

        var expected = SHA256.HashData(Encoding.UTF8.GetBytes("monitor:" + password));
        var group = app.MapGroup("/monitor").ExcludeFromDescription();
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            var authorization = context.Request.Headers.Authorization;
            if (authorization.Count != 1 || !Matches(authorization[0], expected))
            {
                headers.WWWAuthenticate = "Basic realm=\"FlexyParse monitor\", charset=\"UTF-8\"";
                return Results.Unauthorized();
            }
            return await next(invocation).ConfigureAwait(false);
        });
        group.MapGet("", () => Results.Content(Page, "text/html", Encoding.UTF8));
        group.MapGet("/status", (ProcessingMonitor monitor) => Results.Ok(monitor.GetSnapshot()));
    }

    private static bool Matches(string? header, byte[] expected)
    {
        if (header is null || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        var bytes = new byte[header.Length];
        return Convert.TryFromBase64Chars(header.AsSpan(6), bytes, out var length)
            && CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(bytes.AsSpan(0, length)));
    }

    private const string Page = """
        <!doctype html>
        <html lang="en"><head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Monitoring — FlexyParse</title>
        <link rel="stylesheet" href="/app.css">
        <link rel="stylesheet" href="/monitor.css">
        <script src="/monitor.js" defer></script>
        </head><body><main>
        <header><a class="brand" href="/">Flexy<span>Parse</span></a></header>
        <section class="intro"><h1>Document processing</h1><p id="started">Loading…</p></section>
        <section class="card">
          <dl>
            <div><dt>Processed successfully</dt><dd id="processed">—</dd></div>
            <div><dt>Failed</dt><dd id="failed">—</dd></div>
            <div><dt>Processing</dt><dd id="active">—</dd></div>
            <div><dt>Queued</dt><dd id="queued">—</dd></div>
          </dl>
          <p id="sources" hidden></p>
          <table><thead><tr><th>Document</th><th>Status</th><th>Since</th></tr></thead>
          <tbody id="documents"></tbody></table>
          <p id="empty" hidden>No active documents</p>
          <p id="update" class="muted" role="status"></p>
        </section></main></body></html>
        """;
}
