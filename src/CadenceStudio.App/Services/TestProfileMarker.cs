namespace CadenceStudio.App.Services;

/// <summary>
/// Visibly marks an instance running on an isolated developer profile, so it cannot be
/// mistaken for the production instance in the taskbar, window or notification area.
/// </summary>
public static class TestProfileMarker
{
    public const string ProfileVariable = "CADENCE_V2_TEST_PROFILE";
    public const string Suffix = " [TEST PROFILE]";

    public static bool IsActive(string? profileVariableValue) =>
        !string.IsNullOrWhiteSpace(profileVariableValue);

    public static string Decorate(string name, string? profileVariableValue) =>
        IsActive(profileVariableValue) ? name + Suffix : name;

    public static string Decorate(string name) =>
        Decorate(name, Environment.GetEnvironmentVariable(ProfileVariable));
}
