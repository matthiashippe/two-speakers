namespace TwoSpeakers;

/// <summary>A failure the user can fix; the message is shown as it is, the link opens the matching Windows settings.</summary>
sealed class Problem(string message, string? settingsLink = null) : Exception(message)
{
    public string? SettingsLink { get; } = settingsLink;
}
