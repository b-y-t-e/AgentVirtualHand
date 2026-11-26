using AgentVirtualHand.Assist.Safety;
using AgentVirtualHand.Server;

namespace AgentVirtualHand.Assist.Diagnostics;

/// <summary>Sekcja /api/help o trybie tylko do odczytu - doklejana w avh-assist i avh-assist-safe.</summary>
internal static class DiagHelp
{
    public static string Markdown(bool changesAllowedNow)
    {
        var tools = string.Join("\n", DiagTools.All.Select(t =>
            $"- `{t.Name}`{(t.Params.Length == 0 ? "" : " (" + string.Join(", ", t.Params.Select(p => p.Required ? p.Name + "*" : p.Name)) + ")")} - {t.Summary}"));

        var mode = AssistEdition.IsSafe
            ? "This is **avh-assist-safe**: the machine is ALWAYS read-only. `exec`, `exec/start`, stdin and every " +
              "file change (write, upload, mkdir, delete, move) return `403` - there is no way to turn them on."
            : changesAllowedNow
                ? "Changes are **allowed right now** (the person ticked 'Allow changes'). They can untick it any " +
                  "moment or it may run out - then the calls below are your only tools. Prefer them anyway when they are enough."
                : "Changes are **off**: `exec`, `exec/start`, stdin and every file change (write, upload, mkdir, delete, " +
                  "move) return `403`. Only the person at this computer can tick 'Allow changes' - ask them only when " +
                  "a change is really needed, and say exactly what you will do.";

        return $$$"""

            ## Read-only mode and diagnostics (avh-assist)
            {{{mode}}}
            `GET /api/system` shows `changesAllowed`. Reading always works: `fs/list`, `fs/read`, `fs/download`,
            `/api/system`, `/api/session`, the tools below and read-only SQL.

            ### Built-in read-only tools
            `GET /api/diag/tools` - every tool with its arguments (types, defaults, limits).
            `POST /api/diag/run {"tool":"<name>","args":{...}}` - runs within {{{ExecLimits.MaxSyncExecSeconds}}} s, returns the
            same JSON as `exec` (`stdout`, `stderr`, `exitCode`, `timedOut`).
            `POST /api/diag/start {...same...}` -> `{"id"}` for longer runs (`sample`, `cpu-profile`, big searches);
            poll `GET /api/exec/<id>?outOffset=N&errOffset=N&wait={{{ExecLimits.MaxResponseHoldSeconds}}}`, stop with `POST /api/exec/<id>/kill`.
            Arguments are plain values (`*` = required); the scripts are fixed and only read.
            {{{tools}}}

            Examples:
            ```json
            {"tool":"services","args":{"name":"*ELSE*"}}
            {"tool":"search","args":{"path":"C:/ELSE/Service/LOG","pattern":"*.log","regex":"Exception|timeout","newerThanHours":24,"context":2}}
            {"tool":"eventlog","args":{"log":"Application","hours":48,"level":"error","provider":"*ELSE*"}}
            {"tool":"sample","args":{"name":"Else.B2B","seconds":120,"interval":5}}
            ```

            ### Read-only SQL Server queries
            `POST /api/sql/query` - body:
            ```json
            {"connectionString":"Data Source=10.0.0.5;Initial Catalog=prod;User ID=u;Password=p;TrustServerCertificate=true",
             "sql":"SELECT TOP 50 * FROM dbo.Orders ORDER BY Id DESC", "maxRows":200, "timeoutSeconds":20}
            ```
            or `"server"`, `"database"`, `"user"`, `"password"` (no user = Windows login of this machine) instead of
            `connectionString`. Answer: tab-separated text per result set, `NULL` for nulls, `\t \n \\` escaped.
            Only statements starting with `SELECT`, `WITH`, `SET` or `DECLARE`; words that change data or run code
            (`INSERT`, `UPDATE`, `DELETE`, `MERGE`, `INTO`, `EXEC`, `CREATE`, `ALTER`, `DROP`, `BEGIN`, `COMMIT`, ...)
            are refused with `403` anywhere outside strings, comments and `[quoted]` names - quote a column or alias
            in `[...]` if its name trips the check. Everything
            runs in a transaction that is always rolled back. `maxRows` max {{{SqlReadOnly.MaxRowsLimit}}}, timeout max
            {{{ExecLimits.MaxSyncExecSeconds - 2}}} s. SQL errors come back as `422` with the server's message.
            The connection details are usually in the service's `appsettings*.json` - read them with `fs/read`
            and never repeat passwords back in your answers.
            """;
    }
}
