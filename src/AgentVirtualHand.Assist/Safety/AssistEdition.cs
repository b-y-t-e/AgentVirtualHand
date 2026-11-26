namespace AgentVirtualHand.Assist.Safety;

/// <summary>
/// Dwie wersje z jednego kodu. avh-assist: tylko odczyt, zmiany po zaznaczeniu checkboxa w oknie.
/// avh-assist-safe (projekt AgentVirtualHand.Assist.Safe, stala ASSIST_SAFE): tylko odczyt zawsze -
/// checkboxa zmian ani sterowania mysza i klawiatura nie ma, bramki nie da sie otworzyc.
/// </summary>
internal static class AssistEdition
{
#if ASSIST_SAFE
    public const bool IsSafe = true;
    public const string UpdateChannel = "assist-safe";
    public const string StartupValueName = "avh-assist-safe";
    public const string WindowTitle = "Support (read-only)";
#else
    public const bool IsSafe = false;
    public const string UpdateChannel = "assist";
    public const string StartupValueName = "avh-assist";
    public const string WindowTitle = "Support";
#endif
}
