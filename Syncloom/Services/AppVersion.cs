namespace Syncloom.Services;

public static class AppVersion
{
    /// <summary>The installed version of the app, such as "Syncloom 0.4.2".</summary>
    public static string Label => $"Syncloom {typeof(AppVersion).Assembly.GetName().Version?.ToString(3) ?? "?"}";
}
