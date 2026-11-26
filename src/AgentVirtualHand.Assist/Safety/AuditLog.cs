namespace AgentVirtualHand.Assist.Safety;

/// <summary>
/// Log audytu avh-assist na dysku: kazde polaczenie, odczyt, akcja i odmowa, linia po linii.
/// Okno pokazuje tylko kilka ostatnich operacji, wiec pelny slad zostaje tutaj
/// (%APPDATA%\avh-assist\audit.log, w wersji safe avh-assist-safe). Po przekroczeniu limitu
/// biezacy plik przechodzi do audit.log.1. Blad zapisu nie moze zatrzymac obslugi zadania.
/// </summary>
internal sealed class AuditLog(string path)
{
    private const long MaxBytes = 5 * 1024 * 1024;

    private readonly Lock _lock = new();

    public static AuditLog ForThisEdition() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        AssistEdition.StartupValueName,
        "audit.log"));

    public void Write(string kind, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {kind,-7} {OneLine(message)}{Environment.NewLine}";
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                RotateWhenFull();
                File.AppendAllText(path, line);
            }
            catch (IOException) { /* audyt nie moze wywrocic zadania */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void RotateWhenFull()
    {
        var current = new FileInfo(path);
        if (current.Exists && current.Length >= MaxBytes)
            File.Move(path, path + ".1", overwrite: true);
    }

    private static string OneLine(string text) => text.ReplaceLineEndings(" ");
}
