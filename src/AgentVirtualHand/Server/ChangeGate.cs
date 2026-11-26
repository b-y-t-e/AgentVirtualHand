namespace AgentVirtualHand.Server;

/// <summary>
/// Czy klient moze zmieniac maszyne (exec, skrypty, zapis/upload/usuwanie plikow). Brak bramki = zawsze
/// wolno (zwykly host). avh-assist daje tu checkbox w oknie, avh-assist-safe bramke zawsze zamknieta.
/// Odczyty (fs/list, read, download, system, diag) nigdy nie przechodza przez bramke.
/// </summary>
public interface IChangeGate
{
    bool ChangesAllowed { get; }

    /// <summary>Komunikat dla agenta, gdy bramka jest zamknieta: co zrobic zamiast tego.</summary>
    string DeniedMessage { get; }
}

public static class ChangeGates
{
    /// <summary>Wspolny tekst odmowy - ten sam dla loopbacku i dla uploadu strumieniem.</summary>
    public const string ReadOnlyHint =
        "This machine is in read-only mode. Use the read-only tools instead: GET /api/diag/tools, " +
        "POST /api/diag/run, POST /api/sql/query, and fs/list, fs/read, fs/download (see GET /api/help).";

    public static bool Allows(this IChangeGate? gate) => gate?.ChangesAllowed ?? true;

    /// <summary>Odmowa dla sciezki strumieniowej - ten sam ksztalt co 403 z loopbacku (z readOnly).</summary>
    public static LinkResponse ReadOnlyResponse(string message) =>
        LinkResponse.Json(403, new { error = message, readOnly = true });
}

/// <summary>Bramka zmian zamknela sie w trakcie operacji (np. uploadu) - konczy ja odmowa 403.</summary>
public sealed class ChangesClosedException(string message) : IOException(message);
