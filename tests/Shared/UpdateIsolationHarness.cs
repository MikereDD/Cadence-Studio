using CadenceStudio.Core.Updates;

/// <summary>
/// Test-only guard for every harness that exercises updater storage. A root harness binds a fresh
/// disposable root before its first updater call; a child fixture must inherit one and never binds or
/// falls back on its own. Verification checks the exact paths the updater APIs will write.
/// </summary>
internal static class UpdateIsolationHarness
{
    public const int RefusedExitCode = 86;

    public static UpdateStorageLocation BindOrInherit(string label)
    {
        if (Environment.GetEnvironmentVariable(UpdateStorageLocation.IsolationVariable) is not null)
            return RequireInherited();
        // The app-profile variable configures app instances, not updater fixtures. A different value would
        // make update isolation ambiguous, so this harness discards it for itself and its children.
        if (Environment.GetEnvironmentVariable(UpdateStorageLocation.TestProfileVariable) is { } profile &&
            !string.IsNullOrWhiteSpace(profile))
        {
            Console.WriteLine($"Update isolation: not applying inherited {UpdateStorageLocation.TestProfileVariable} to updater fixtures.");
            Environment.SetEnvironmentVariable(UpdateStorageLocation.TestProfileVariable, null);
        }
        var root = Path.Combine(Path.GetTempPath(), $"CadenceStudio-{label}-{Guid.NewGuid():N}");
        var location = UpdateStorageLocation.EstablishIsolation(root);
        Verify(location, root);
        Console.WriteLine("Update isolation root: " + location.ProfileRoot);
        return location;
    }

    public static UpdateStorageLocation RequireInherited()
    {
        var inherited = Environment.GetEnvironmentVariable(UpdateStorageLocation.IsolationVariable) ??
            throw new InvalidOperationException("Refusing to run: no inherited update isolation root.");
        var location = UpdateStorageLocation.Current;
        Verify(location, inherited);
        return location;
    }

    /// <summary>For child fixture modes: refuse with <see cref="RefusedExitCode"/> instead of running.</summary>
    public static bool TryRequireInherited()
    {
        try
        {
            RequireInherited();
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or IOException)
        {
            Console.Error.WriteLine("Refusing to run fixture: " + exception.Message);
            return false;
        }
    }

    public static void Verify(UpdateStorageLocation location, string expectedRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedRoot));
        var production = Path.GetFullPath(UpdateStorageLocation.ProductionProfileRoot);
        Require(location.IsIsolated, "update storage is not isolated");
        Require(Same(location.ProfileRoot, root), $"update storage root {location.ProfileRoot} is not {root}");
        Require(!Overlaps(root, production), "disposable root overlaps the production profile");
        // The API surface the store, cleanup, health handshake and replay store actually use.
        foreach (var path in new[] { location.UpdatesRoot, location.UpdateTrustRoot,
                     UpdateTransactionPaths.UpdatesRoot, new ManifestReplayStateStore().StatePath })
        {
            Require(Inside(path, root), $"{path} is outside the disposable root");
            Require(!Overlaps(path, production), $"{path} resolves into the production profile");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Refusing to run: " + message + ".");
    }

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Same(string a, string b) => string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);
    private static bool Inside(string path, string root) =>
        Full(path).StartsWith(Full(root) + "\\", StringComparison.OrdinalIgnoreCase);
    private static bool Overlaps(string a, string b) => Same(a, b) || Inside(a, b) || Inside(b, a);
}
