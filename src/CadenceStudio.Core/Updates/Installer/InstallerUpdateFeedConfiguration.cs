namespace CadenceStudio.Core.Updates.Installer;

// Production feed binding. Qualification builds replace exactly this file (and ReleaseTrustAnchor.cs)
// through CadenceQualificationBuild; release packaging never sets that property.
public static class InstallerUpdateFeedConfiguration
{
    public const bool IsQualificationBuild = false;

    public static IInstallerUpdateFeed Create() => new HttpsInstallerUpdateFeed();
}
