using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Citiizen.Api;

namespace Abyssal.SqlAdminer;

/// <summary>
/// Self-hosted HTTP server on 127.0.0.1. Serves a single-page UI plus a small JSON API
/// over <see cref="PgClient"/>.
/// </summary>
internal sealed class AdminerServer : IAsyncDisposable
{
    private readonly PgClient _pg;
    private readonly ILogger _log;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private readonly string _indexHtml;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    public AdminerServer(PgClient pg, ILogger log, int port)
    {
        _pg = pg;
        _log = log;
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _indexHtml = LoadEmbeddedHtml();
    }

    public void Start()
    {
        _listener.Start();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* already stopped */ }
        if (_loop != null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.Warn($"AdminerServer loop exited with: {ex.GetType().Name}: {ex.Message}"); }
        }
        _listener.Close();
        _cts.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = Task.Run(() => HandleAsync(ctx, ct), ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            await RouteAsync(ctx, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"Request {ctx.Request.HttpMethod} {ctx.Request.Url?.PathAndQuery} threw: {ex.GetType().Name}: {ex.Message}");
            await WriteJsonAsync(ctx.Response, 500, new { error = ex.Message }, ct);
        }
        finally
        {
            try { ctx.Response.OutputStream.Close(); } catch { }
        }
    }

    private async Task RouteAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var path = req.Url?.AbsolutePath ?? "/";
        var method = req.HttpMethod;

        if (method == "GET" && path == "/")
        {
            await WriteHtmlAsync(ctx.Response, _indexHtml, ct);
            return;
        }

        if (method == "GET" && path == "/api/tables")
        {
            var tables = await _pg.ListTablesAsync(ct);
            await WriteJsonAsync(ctx.Response, 200, tables, ct);
            return;
        }

        if (method == "GET" && path == "/api/columns")
        {
            string schema = req.QueryString["schema"] ?? "public";
            string table = req.QueryString["table"] ?? throw new ArgumentException("Missing 'table' query param.");
            var info = await _pg.GetColumnsAsync(schema, table, ct);
            await WriteJsonAsync(ctx.Response, 200, info, ct);
            return;
        }

        if (method == "GET" && path == "/api/rows")
        {
            string schema = req.QueryString["schema"] ?? "public";
            string table = req.QueryString["table"] ?? throw new ArgumentException("Missing 'table' query param.");
            int limit = int.TryParse(req.QueryString["limit"], out var l) ? Math.Clamp(l, 1, 1000) : 100;
            int offset = int.TryParse(req.QueryString["offset"], out var o) ? Math.Max(o, 0) : 0;
            var page = await _pg.GetRowsAsync(schema, table, limit, offset, ct);
            await WriteJsonAsync(ctx.Response, 200, SerializeRows(page), ct);
            return;
        }

        if (method == "POST" && path == "/api/sql")
        {
            var body = await ReadJsonAsync<SqlRequest>(req, ct);
            if (string.IsNullOrWhiteSpace(body?.Sql)) { await WriteJsonAsync(ctx.Response, 400, new { error = "Empty sql." }, ct); return; }
            var page = await _pg.ExecuteSqlAsync(body.Sql, ct);
            await WriteJsonAsync(ctx.Response, 200, SerializeRows(page), ct);
            return;
        }

        if (method == "POST" && path == "/api/rows")
        {
            string schema = req.QueryString["schema"] ?? "public";
            string table = req.QueryString["table"] ?? throw new ArgumentException("Missing 'table' query param.");
            var body = await ReadJsonAsync<Dictionary<string, JsonElement>>(req, ct);
            var values = ConvertElements(body);
            int affected = await _pg.InsertAsync(schema, table, values, ct);
            await WriteJsonAsync(ctx.Response, 200, new { rowsAffected = affected }, ct);
            return;
        }

        if (method == "PATCH" && path == "/api/rows")
        {
            string schema = req.QueryString["schema"] ?? "public";
            string table = req.QueryString["table"] ?? throw new ArgumentException("Missing 'table' query param.");
            var body = await ReadJsonAsync<UpdateRequest>(req, ct);
            if (body == null) { await WriteJsonAsync(ctx.Response, 400, new { error = "Bad body." }, ct); return; }
            int affected = await _pg.UpdateAsync(schema, table, ConvertElements(body.Pk), ConvertElements(body.Set), ct);
            await WriteJsonAsync(ctx.Response, 200, new { rowsAffected = affected }, ct);
            return;
        }

        if (method == "DELETE" && path == "/api/rows")
        {
            string schema = req.QueryString["schema"] ?? "public";
            string table = req.QueryString["table"] ?? throw new ArgumentException("Missing 'table' query param.");
            var body = await ReadJsonAsync<DeleteRequest>(req, ct);
            if (body == null) { await WriteJsonAsync(ctx.Response, 400, new { error = "Bad body." }, ct); return; }
            int affected = await _pg.DeleteAsync(schema, table, ConvertElements(body.Pk), ct);
            await WriteJsonAsync(ctx.Response, 200, new { rowsAffected = affected }, ct);
            return;
        }

        ctx.Response.StatusCode = 404;
    }

    // ---- Serialization helpers ----

    /// <summary>Project the raw .NET values into JSON-friendly strings/primitives.</summary>
    private static object SerializeRows(RowsPage page) => new
    {
        columns = page.Columns,
        rows = page.Rows.Select(r => r.Select(JsonValue).ToArray()).ToArray(),
        total = page.Total,
        rowsAffected = page.RecordsAffected,
    };

    private static object? JsonValue(object? v) => v switch
    {
        null => null,
        DBNull => null,
        DateTime dt => dt.ToString("o"),
        DateTimeOffset dto => dto.ToString("o"),
        TimeSpan ts => ts.ToString(),
        byte[] bytes => Convert.ToBase64String(bytes),
        decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => v is IConvertible || v is string ? v : v.ToString(),
    };

    private static Dictionary<string, object?> ConvertElements(Dictionary<string, JsonElement>? source)
    {
        var dict = new Dictionary<string, object?>(source?.Count ?? 0);
        if (source == null) return dict;
        foreach (var kv in source) dict[kv.Key] = ElementToObject(kv.Value);
        return dict;
    }

    private static object? ElementToObject(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => e.GetRawText(),
    };

    // ---- Plumbing ----

    private static async Task<T?> ReadJsonAsync<T>(HttpListenerRequest req, CancellationToken ct)
    {
        using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
        var body = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(body)) return default;
        return JsonSerializer.Deserialize<T>(body, JsonOpts);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int status, object payload, CancellationToken ct)
    {
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes(json);
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes, ct);
    }

    private static async Task WriteHtmlAsync(HttpListenerResponse res, string html, CancellationToken ct)
    {
        res.StatusCode = 200;
        res.ContentType = "text/html; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(html);
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes, ct);
    }

    private static string LoadEmbeddedHtml()
    {
        var asm = typeof(AdminerServer).Assembly;
        var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("index.html", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Embedded ui/index.html not found.");
        using var stream = asm.GetManifestResourceStream(resName)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // ---- DTOs ----

    private sealed class SqlRequest { public string? Sql { get; set; } }
    private sealed class UpdateRequest
    {
        public Dictionary<string, JsonElement>? Pk { get; set; }
        public Dictionary<string, JsonElement>? Set { get; set; }
    }
    private sealed class DeleteRequest { public Dictionary<string, JsonElement>? Pk { get; set; } }
}
