namespace CadenceStudio.Core;

public static class ProductInfo
{
    public const string Name = "Cadence Studio";
    public const string AppId = "cadence-studio";
    public const string DisplayVersion = "v1.9.0-dev.2";
    public const string InformationalVersion = "1.9.0-dev.2";
    public const string UpdateChannel = "development";
    public const int ReleaseManifestSchemaVersion = 3;
    public const int UpdaterProtocolVersion = 3;
    public const string SourceRepositoryUrl = "https://github.com/MikereDD/Cadence-Studio";
    public const string ReleaseAssetProductName = "Cadence-Studio";
    public static ProductBuildClassification Build => ProductBuildClassification.Current;
}
