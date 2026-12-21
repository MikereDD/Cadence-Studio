using System.Text.Json;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Durable stop after an unrecoverable transaction (rollback failed or repeated interruption). While
/// present, no automatic update is attempted and the user is directed to manual repair with Setup.
/// It clears only when the running installation verifies completely against its own install receipt.
/// </summary>
public static class InstallerUpdateBlock
{
    public static string PathFor() => Path.Combine(UpdateStorageLocation.Current.UpdateTrustRoot, "installer-update-blocked.json");

    public static void Write(string transactionId, string reason)
    {
        var root = UpdateStorageLocation.Current.UpdateTrustRoot;
        Directory.CreateDirectory(root);
        UpdateTransactionPaths.RejectReparsePoints(root);
        var path = UpdateTransactionPaths.Canonical(PathFor());
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            transactionId,
            reason = reason.Length > 1024 ? reason[..1024] : reason,
            blockedUtc = DateTimeOffset.UtcNow
        }));
        File.Move(temporary, path, overwrite: true);
    }

    public static string? Read()
    {
        var path = PathFor();
        if (!File.Exists(path)) return null;
        UpdateTransactionPaths.Canonical(path);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.TryGetProperty("reason", out var reason) ? reason.GetString() ?? "Blocked." : "Blocked.";
        }
        catch (JsonException) { return "Update block record is unreadable."; }
    }

    /// <summary>Clears the block when the running installation is coherent again (e.g. repaired by manual Setup).</summary>
    public static bool TryClear(Func<bool> installationVerifies)
    {
        var path = PathFor();
        if (!File.Exists(path)) return true;
        if (!installationVerifies()) return false;
        UpdateTransactionPaths.Canonical(path);
        File.Delete(path);
        return true;
    }
}
