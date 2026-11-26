using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace AgentVirtualHand.Assist.Diagnostics;

public sealed record SqlQueryRequest(
    string? ConnectionString,
    string? Server,
    string? Database,
    string? User,
    string? Password,
    bool? IntegratedSecurity,
    string? Sql,
    int? MaxRows,
    int? TimeoutSeconds);

/// <summary>Zapytanie zakonczylo albo zatwierdzilo transakcje, w ktorej szlo - wycofanie by go nie cofnelo.</summary>
public sealed class TransactionEndedException()
    : InvalidOperationException("The statement ended the transaction it was run in - refused.");

/// <summary>
/// Zapytanie SQL Server tylko do odczytu. Trzy zapory, jak w mTiles:
/// 1) <see cref="SqlReadGuard"/> - tylko SELECT/WITH/SET/DECLARE, bez slow zmieniajacych dane;
/// 2) wszystko w transakcji, ktora ZAWSZE jest wycofywana - nawet gdyby cos przeszlo przez 1);
/// 3) sprawdzenie, ze transakcja wciaz jest ta sama (nikt jej nie zatwierdzil po drodze).
/// Plus ApplicationIntent=ReadOnly (na replice AlwaysOn trafia na kopie tylko do odczytu).
/// </summary>
public static class SqlReadOnly
{
    public const int DefaultMaxRows = 200;
    public const int MaxRowsLimit = 5000;
    private const int MaxCellChars = 4000;

    /// <summary>Slowa connection stringa, ktore cos zakladaja albo dolaczaja pliki - nie w trybie odczytu.</summary>
    private static readonly string[] ForbiddenKeywords = ["AttachDBFilename", "User Instance", "Initial File Name"];

    /// <summary>
    /// Polaczenie tylko do odczytu albo blad danych (Error). Slowo z <see cref="ForbiddenKeywords"/> to odmowa,
    /// nie zly format - rzuca wtedy <see cref="UnauthorizedAccessException"/>, jak <see cref="SqlReadGuard"/>.
    /// </summary>
    public static (SqlConnectionStringBuilder? Builder, string? Error) BuildConnection(SqlQueryRequest r, int timeoutSeconds)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            if (!string.IsNullOrWhiteSpace(r.ConnectionString))
            {
                builder = new SqlConnectionStringBuilder(r.ConnectionString);
                foreach (var key in ForbiddenKeywords)
                    if (builder.ContainsKey(key) && !string.IsNullOrEmpty(builder[key]?.ToString()) && builder[key] is not false)
                        throw new UnauthorizedAccessException($"Connection string keyword '{key}' is not allowed.");
            }
            else if (!string.IsNullOrWhiteSpace(r.Server))
            {
                builder = new SqlConnectionStringBuilder { DataSource = r.Server };
                if (!string.IsNullOrWhiteSpace(r.Database)) builder.InitialCatalog = r.Database;
                if (!string.IsNullOrWhiteSpace(r.User))
                {
                    builder.UserID = r.User;
                    builder.Password = r.Password ?? "";
                }
                else builder.IntegratedSecurity = r.IntegratedSecurity ?? true;
                builder.TrustServerCertificate = true;
                builder.Encrypt = SqlConnectionEncryptOption.Optional;
            }
            else return (null, "Give 'connectionString' or 'server' (+ 'database', 'user'/'password' or integratedSecurity).");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            return (null, "Invalid connection string: " + ex.Message);
        }

        builder.ApplicationIntent = ApplicationIntent.ReadOnly;
        builder.ApplicationName = "avh-assist (read-only)";
        builder.Pooling = false;
        builder.MultipleActiveResultSets = false;
        builder.ConnectTimeout = Math.Clamp(builder.ConnectTimeout, 1, Math.Min(15, timeoutSeconds));
        return (builder, null);
    }

    /// <summary>Opis celu do logu - bez hasla.</summary>
    public static string Describe(SqlConnectionStringBuilder b) =>
        $"{b.DataSource}/{(string.IsNullOrEmpty(b.InitialCatalog) ? "(default db)" : b.InitialCatalog)}";

    /// <summary>
    /// Cale zadanie - polaczenie, sprawdzenia i zapytanie - miesci sie w <paramref name="timeoutSeconds"/>, zeby
    /// odpowiedz zdazyla wrocic jednym obiegiem linku. Po przekroczeniu rzuca <see cref="TimeoutException"/>.
    /// </summary>
    public static async Task<string> RunAsync(SqlConnectionStringBuilder builder, string sql, int maxRows, int timeoutSeconds, CancellationToken ct)
    {
        SqlReadGuard.Validate(sql);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            return await RunInRolledBackTransactionAsync(builder, sql, maxRows, timeoutSeconds, budget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SqlException
            && budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The query did not finish within {timeoutSeconds} s (connecting included) - narrow it.");
        }
    }

    private static async Task<string> RunInRolledBackTransactionAsync(SqlConnectionStringBuilder builder, string sql, int maxRows,
        int timeoutSeconds, CancellationToken ct)
    {
        await using var conn = new SqlConnection(builder.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        var startedIn = await TransactionIdAsync(conn, transaction, ct).ConfigureAwait(false);
        var output = new StringBuilder();
        try
        {
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = sql;
                cmd.CommandTimeout = timeoutSeconds;
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await FormatAsync(reader, maxRows, output, ct).ConfigureAwait(false);
            }

            if (!await StillOpenAsync(conn, transaction, ct).ConfigureAwait(false)
                || (startedIn is { } before && await TransactionIdAsync(conn, transaction, ct).ConfigureAwait(false) is { } after && after != before))
                throw new TransactionEndedException();
        }
        finally
        {
            // Zawsze - po to jest ta transakcja.
            try { if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (InvalidOperationException) { /* juz zakonczona - TransactionEndedException mowi reszte */ }
        }

        return output.ToString();
    }

    private static async Task FormatAsync(DbDataReader reader, int maxRows, StringBuilder output, CancellationToken ct)
    {
        var set = 0;
        do
        {
            if (reader.FieldCount == 0) continue;
            set++;
            if (set > 1) output.Append('\n');
            output.Append("-- result ").Append(set).Append('\n');

            for (int i = 0; i < reader.FieldCount; i++)
            {
                if (i > 0) output.Append('\t');
                output.Append(Cell(reader.GetName(i)));
            }
            output.Append('\n');

            var rows = 0;
            var more = false;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (rows >= maxRows || output.Length > Server.ExecLimits.MaxOutputCharsPerStream)
                {
                    more = true;
                    break;
                }
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    if (i > 0) output.Append('\t');
                    output.Append(Value(reader, i));
                }
                output.Append('\n');
                rows++;
            }
            output.Append(more
                ? $"-- {rows} rows shown, more available (raise maxRows up to {MaxRowsLimit} or narrow the query)\n"
                : $"-- {rows} rows\n");
        }
        while (await reader.NextResultAsync(ct).ConfigureAwait(false));

        if (set == 0) output.Append("-- no result set\n");
    }

    private static string Value(DbDataReader reader, int i)
    {
        if (reader.IsDBNull(i)) return "NULL";
        var value = reader.GetValue(i);
        var text = value switch
        {
            DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture),
            byte[] bytes => "0x" + Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 64))) + (bytes.Length > 64 ? $"... ({bytes.Length} bytes)" : ""),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
        return Cell(text);
    }

    private static string Cell(string text)
    {
        if (text.Length > MaxCellChars) text = text[..MaxCellChars] + "...";
        return text.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
    }

    /// <summary>Id transakcji serwera (SQL Server 2016+, bez uprawnien); null na starszych.</summary>
    private static async Task<long?> TransactionIdAsync(SqlConnection conn, SqlTransaction transaction, CancellationToken ct)
    {
        try
        {
            await using var check = conn.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = "SELECT CURRENT_TRANSACTION_ID()";
            return Convert.ToInt64(await check.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static async Task<bool> StillOpenAsync(SqlConnection conn, SqlTransaction transaction, CancellationToken ct)
    {
        if (transaction.Connection is null) return false;
        try
        {
            await using var check = conn.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = "SELECT @@TRANCOUNT";
            return Convert.ToInt32(await check.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
