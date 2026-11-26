namespace AgentVirtualHand.Assist.Diagnostics;

/// <summary>
/// Pierwsza zapora zapytan SQL Server w trybie tylko do odczytu - wzorowana na SqlGuard z mTiles.
/// Kazde zdanie wsadu musi zaczynac sie od SELECT/WITH/SET/DECLARE, a slowa zmieniajace dane lub
/// uruchamiajace kod sa zablokowane wszedzie poza napisami i komentarzami (lepiej odrzucic kolumne
/// [update], niz przepuscic UPDATE). Druga zapora jest w <see cref="SqlReadOnly"/>: transakcja
/// zawsze wycofywana.
/// </summary>
public static class SqlReadGuard
{
    private static readonly HashSet<string> AllowedFirstWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "SET", "DECLARE",
    };

    /// <summary>Slowa, ktore w zapytaniu do odczytu nie maja czego szukac - gdziekolwiek poza napisami.</summary>
    private static readonly string[] BlockedAnywhere =
    [
        "INSERT", "UPDATE", "DELETE", "MERGE", "INTO", "UPDATETEXT", "WRITETEXT",
        "EXEC", "EXECUTE", "SP_EXECUTESQL", "XP_CMDSHELL",
        "CREATE", "DROP", "ALTER", "TRUNCATE", "RENAME", "ENABLE", "DISABLE",
        "GRANT", "REVOKE", "DENY",
        "BULK", "OPENQUERY", "OPENROWSET", "OPENDATASOURCE", "OPENXML",
        "BACKUP", "RESTORE", "DBCC", "KILL", "SHUTDOWN", "RECONFIGURE", "CHECKPOINT",
        "BEGIN", "COMMIT", "ROLLBACK", "SAVE", "WAITFOR", "USE", "GO",
        "QUOTED_IDENTIFIER",
    ];

    /// <summary>Rzuca <see cref="UnauthorizedAccessException"/>, gdy zapytanie nie jest czystym odczytem.</summary>
    public static void Validate(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException("Empty SQL query.");

        // Niezamkniety napis, nazwa albo komentarz: serwer i tak by odrzucil, a my nie wiemy, co jest w srodku.
        if (IsUnterminated(sql))
            throw new UnauthorizedAccessException("Unterminated string, [name] or /* comment */ - refused.");

        var statements = SplitStatements(sql);
        if (statements.Count == 0)
            throw new ArgumentException("Empty SQL query.");

        foreach (var statement in statements)
        {
            var first = FirstWord(statement);
            if (!AllowedFirstWords.Contains(first))
                throw new UnauthorizedAccessException(
                    $"Statement '{first.ToUpperInvariant()}' is not allowed - read-only queries may start with SELECT, WITH, SET or DECLARE.");
        }

        foreach (var word in BlockedAnywhere)
            if (ContainsWordOutsideStrings(sql, word))
                throw new UnauthorizedAccessException(
                    $"'{word}' is not allowed in a read-only query.");

        if (ContainsSequenceAdvance(sql))
            throw new UnauthorizedAccessException(
                "'NEXT VALUE FOR' is not allowed in a read-only query - it advances a sequence, and a rollback does not undo that.");
    }

    /// <summary>Zdania wsadu, pociete na ';' poza napisami i komentarzami, bez komentarzy na poczatku.</summary>
    internal static IReadOnlyList<string> SplitStatements(string sql)
    {
        var cuts = new List<int>();
        ScanOutsideStrings(sql, (s, i) =>
        {
            if (s[i] == ';') cuts.Add(i);
            return false;
        });

        var statements = new List<string>();
        var start = 0;
        foreach (var cut in cuts.Append(sql.Length))
        {
            var statement = StripLeadingComments(sql[start..cut]).TrimEnd();
            if (statement.Length > 0) statements.Add(statement);
            start = Math.Min(cut + 1, sql.Length);
        }
        return statements;
    }

    internal static bool IsUnterminated(string sql)
    {
        ScanOutsideStrings(sql, (_, _) => false, out var unterminated);
        return unterminated;
    }

    internal static bool ContainsWordOutsideStrings(string sql, string word) =>
        ScanOutsideStrings(sql, (s, i) => IsWordAt(s, i, word));

    /// <summary>
    /// NEXT VALUE FOR bierze wartosc z sekwencji poza transakcja - wycofanie jej nie cofa. Samo NEXT
    /// zostaje dozwolone (OFFSET ... FETCH NEXT), wiec szukamy NEXT, po ktorym (za bialymi znakami
    /// i komentarzami) stoi VALUE.
    /// </summary>
    internal static bool ContainsSequenceAdvance(string sql) =>
        ScanOutsideStrings(sql, (s, i) =>
            IsWordAt(s, i, "NEXT") && IsWordAt(StripLeadingComments(s[(i + "NEXT".Length)..]), 0, "VALUE"));

    private static bool IsWordAt(string sql, int position, string word) =>
        position + word.Length <= sql.Length
        && StartsToken(sql, position)
        && string.Compare(sql, position, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0
        && (position + word.Length == sql.Length || !IsWordChar(sql[position + word.Length]));

    /// <summary>
    /// Czy slowo na <paramref name="position"/> jest osobnym tokenem dla SQL Server. Ciag zaczynajacy sie od
    /// cyfry to liczba, nie identyfikator - serwer odcina ja od slowa doklejonego zaraz za nia
    /// (1UPDATE, 0xCOMMIT, 1e5EXEC), wiec takie slowo tez trzeba sprawdzic.
    /// </summary>
    private static bool StartsToken(string sql, int position)
    {
        var tokenStart = position;
        while (tokenStart > 0 && IsWordChar(sql[tokenStart - 1])) tokenStart--;
        return tokenStart == position || char.IsAsciiDigit(sql[tokenStart]);
    }

    // '@' i '#' sa granica slowa: zmienna @update albo tabela #delete odrzuca zapytanie - lepiej
    // falszywy alarm niz dziura.
    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    private delegate bool CharPredicate(string sql, int position);

    /// <summary>
    /// Przechodzi tekst z pominieciem napisow ('...', N'...'), identyfikatorow ([...], "...") i komentarzy
    /// (--, /* */, takze zagniezdzonych - SQL Server je zagniezdza). Identyfikatory trzeba pominac, bo
    /// apostrof w [x'] inaczej "otworzylby" napis i schowal przed sprawdzeniem dalsza czesc wsadu.
    /// "..." jest identyfikatorem tylko przy QUOTED_IDENTIFIER ON (domyslne w SqlClient) - dlatego
    /// QUOTED_IDENTIFIER jest zablokowane.
    /// </summary>
    private static bool ScanOutsideStrings(string sql, CharPredicate match) => ScanOutsideStrings(sql, match, out _);

    private static bool ScanOutsideStrings(string sql, CharPredicate match, out bool unterminated)
    {
        unterminated = false;
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];

            if (c is '\'' or '"' or '[')
            {
                var close = c == '[' ? ']' : c;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == close && i + 1 < sql.Length && sql[i + 1] == close) { i += 2; continue; }
                    if (sql[i] == close) break;
                    i++;
                }
                if (i >= sql.Length) unterminated = true;
                continue;
            }

            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                continue;
            }

            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var depth = 1;
                i += 2;
                while (i < sql.Length && depth > 0)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; continue; }
                    if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; i += 2; continue; }
                    i++;
                }
                if (depth > 0) unterminated = true;
                i--;
                continue;
            }

            if (match(sql, i))
                return true;
        }

        return false;
    }

    private static string StripLeadingComments(string sql)
    {
        int i = 0;
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i])) { i++; continue; }
            if (i + 1 < sql.Length && sql[i] == '-' && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                continue;
            }
            if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*')
            {
                var depth = 1;
                i += 2;
                while (i < sql.Length && depth > 0)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; continue; }
                    if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; i += 2; continue; }
                    i++;
                }
                continue;
            }
            break;
        }
        return i < sql.Length ? sql[i..] : string.Empty;
    }

    private static string FirstWord(string sql)
    {
        int end = 0;
        while (end < sql.Length && !char.IsWhiteSpace(sql[end]) && sql[end] != '(' && sql[end] != ';' && sql[end] != '*' && sql[end] != '@')
            end++;
        return sql[..end];
    }
}
