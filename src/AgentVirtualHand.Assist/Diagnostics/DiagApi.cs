using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentVirtualHand.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;

namespace AgentVirtualHand.Assist.Diagnostics;

/// <summary>
/// Diagnostyka tylko do odczytu: gotowe narzedzia (<see cref="DiagTools"/>) i zapytania SQL
/// (<see cref="SqlReadOnly"/>). Dzialaja zawsze - takze gdy bramka zmian jest zamknieta - bo nie
/// pozwalaja uruchomic niczego poza wlasnymi, stalymi skryptami. Siedza za AuthFilter jak reszta /api.
/// </summary>
public sealed class DiagApi(ShellRunner shell, Action<string, string> audit, Action<string>? activity = null)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Cel w logu odmowy, gdy connection string odrzucono, zanim dalo sie go opisac.</summary>
    private const string UnknownSqlTarget = "(refused connection string)";

    public void Map(RouteGroupBuilder api)
    {
        api.MapGet("/diag/tools", () => Results.Json(DiagTools.Describe(), Json));

        api.MapPost("/diag/run", (Delegate)(async (HttpContext ctx) =>
        {
            var (_, command, error) = await PrepareAsync(ctx);
            if (error is not null) return error;

            var result = await shell.RunAsync(command!, null, ExecLimits.MaxSyncExecSeconds, ctx.RequestAborted);
            return Results.Json(result, Json);
        }));

        api.MapPost("/diag/start", (Delegate)(async (HttpContext ctx) =>
        {
            var (tool, command, error) = await PrepareAsync(ctx, background: true);
            if (error is not null) return error;

            var managed = shell.Start(command!, null);
            if (tool!.AfterExit is { } cleanup)
                _ = managed.Exited.ContinueWith(_ => RunAfterExitAsync(tool.Name, cleanup), TaskScheduler.Default).Unwrap();
            return Results.Json(new { id = managed.Id, startedAt = managed.StartedAt, tool = tool!.Name }, Json);
        }));

        api.MapPost("/sql/query", (Delegate)(async (HttpContext ctx) =>
        {
            SqlQueryRequest? request;
            try { request = await ctx.Request.ReadFromJsonAsync<SqlQueryRequest>(Json); }
            catch (JsonException ex) { return Bad("Invalid JSON in body: " + ex.Message + " (remember to double backslashes)."); }
            if (request is null || string.IsNullOrWhiteSpace(request.Sql)) return Bad("Field 'sql' is required.");

            var timeout = Math.Clamp(request.TimeoutSeconds ?? ExecLimits.MaxSyncExecSeconds - 2, 1, ExecLimits.MaxSyncExecSeconds - 2);
            var maxRows = Math.Clamp(request.MaxRows ?? SqlReadOnly.DefaultMaxRows, 1, SqlReadOnly.MaxRowsLimit);
            SqlConnectionStringBuilder? builder;
            string? connError;
            try { (builder, connError) = SqlReadOnly.BuildConnection(request, timeout); }
            catch (UnauthorizedAccessException ex) { return SqlDenied(UnknownSqlTarget, request.Sql, ex.Message); }
            if (builder is null) return Bad(connError!);

            var target = SqlReadOnly.Describe(builder);
            if (RefuseUnlessReadOnly(request.Sql, target) is { } refused) return refused;
            audit("sql", $"{target}: {Trim(OneLine(request.Sql))}");
            activity?.Invoke($"Database read: {target}");

            try
            {
                var text = await SqlReadOnly.RunAsync(builder, request.Sql, maxRows, timeout, ctx.RequestAborted);
                return Results.Text(text, "text/plain; charset=utf-8");
            }
            catch (UnauthorizedAccessException ex)
            {
                return SqlDenied(target, request.Sql, ex.Message);
            }
            catch (TransactionEndedException ex)
            {
                audit("deny", $"sql {target}: {ex.Message}");
                return Results.Json(new { error = ex.Message, readOnly = true }, Json, statusCode: 403);
            }
            catch (TimeoutException ex)
            {
                return Results.Json(new { error = ex.Message, timedOut = true }, Json, statusCode: 422);
            }
            catch (SqlException ex)
            {
                return Results.Json(new { error = ex.Message, number = ex.Number }, Json, statusCode: 422);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, Json, statusCode: 422);
            }
        }));
    }

    /// <summary>
    /// Zapytanie odrzucone przez straznika nie jest odczytem - odmowa idzie do audytu jako "deny", zanim
    /// cokolwiek zapisze je jako operacje albo pokaze w oknie jako odczyt bazy. Zapytanie bez tresci
    /// (np. same komentarze) to blad agenta, nie odmowa - dostaje 400.
    /// </summary>
    private IResult? RefuseUnlessReadOnly(string sql, string target)
    {
        try
        {
            SqlReadGuard.Validate(sql);
            return null;
        }
        catch (ArgumentException ex)
        {
            return Bad(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return SqlDenied(target, sql, ex.Message);
        }
    }

    private IResult SqlDenied(string target, string sql, string reason)
    {
        audit("deny", Trim($"403 sql {target}: {reason} | {OneLine(sql)}"));
        return Results.Json(new { error = reason, readOnly = true }, Json, statusCode: 403);
    }

    private async Task<(DiagTool? Tool, PreparedCommand? Command, IResult? Error)> PrepareAsync(HttpContext ctx, bool background = false)
    {
        JsonObject? body;
        try { body = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted) as JsonObject; }
        catch (JsonException ex) { return (null, null, Bad("Invalid JSON in body: " + ex.Message + " (remember to double backslashes in Windows paths).")); }
        if (body is null) return (null, null, Bad("Expected a JSON object: {\"tool\": \"...\", \"args\": {...}}."));

        var name = body["tool"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (DiagTools.Find(name) is not { } tool)
            return (null, null, Bad($"Unknown tool '{name}'. Known: {string.Join(", ", DiagTools.All.Select(t => t.Name))} (GET /api/diag/tools)."));

        if (body["args"] is not null and not JsonObject)
            return (null, null, Bad("Field 'args' must be a JSON object."));

        if (tool.BackgroundOnly && !background)
            return (null, null, Bad($"Tool '{tool.Name}' runs longer than a single call allows - use POST /api/diag/start and poll GET /api/exec/<id>."));

        var (args, error) = DiagTools.Validate(tool, body["args"] as JsonObject);
        if (args is null) return (null, null, Bad(error!));

        var argsText = args.Where(kv => kv.Value is not null).Select(kv => $"{kv.Key}={kv.Value!.ToJsonString()}");
        audit("diag", (background ? "[bg] " : "") + Trim($"{tool.Name} {string.Join(" ", argsText)}"));
        activity?.Invoke($"Read-only tool: {tool.Name}");

        try { return (tool, PreparedCommand.FromScript(DiagTools.BuildScript(tool, args), "powershell"), null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null, Results.Json(new { error = "Could not prepare the tool: " + ex.Message }, Json, statusCode: 500));
        }
    }

    /// <summary>
    /// Sprzatanie po narzedziu w tle - takze gdy proces zostal zabity (kill, "Allow changes" odznaczone),
    /// bo wtedy jego wlasny finally nie ruszyl. Blad sprzatania idzie tylko do audytu.
    /// </summary>
    private async Task RunAfterExitAsync(string toolName, string script)
    {
        try
        {
            var result = await shell.RunAsync(PreparedCommand.FromScript(script, "powershell"), null,
                ExecLimits.MaxSyncExecSeconds, CancellationToken.None);
            if (result.ExitCode != 0)
                audit("diag", Trim($"{toolName} cleanup failed ({result.ExitCode}): {OneLine(result.Stderr)}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            audit("diag", Trim($"{toolName} cleanup failed: {ex.Message}"));
        }
    }

    private static IResult Bad(string message) => Results.Json(new { error = message }, Json, statusCode: 400);

    private static string OneLine(string text) => string.Join(' ', text.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    private static string Trim(string text) => text.Length <= 200 ? text : text[..200] + "...";
}
