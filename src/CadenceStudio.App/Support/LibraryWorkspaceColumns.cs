namespace CadenceStudio.App.Support;

/// <summary>The existing workspace allocation policy, with V1.3's adaptive Library target.</summary>
public static class LibraryWorkspaceColumns
{
    public static (double Library, double Queue) Calculate(double workspaceWidth)
    {
        var library = Math.Clamp(workspaceWidth * 0.30d, 265d, 600d);
        var queue = Math.Clamp(workspaceWidth * 0.220d, 235d, 300d);
        // Keep the original shortfall distribution and lower bounds. At supported
        // window widths this protects a 360-DIP center; no other panel policy changes.
        var center = workspaceWidth - library - queue - 24d;
        if (center < 360d)
        {
            var shortfall = 360d - center;
            library = Math.Max(245d, library - shortfall * 0.6d);
            queue = Math.Max(215d, queue - shortfall * 0.4d);
        }
        return (library, queue);
    }
}
