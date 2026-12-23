using CadenceStudio.Core.Updates;
using CadenceStudio.Core.Updates.Installer;

namespace CadenceStudio.Core;

public enum ProductBuildKind
{
    Production,
    Development,
    Qualification,
    Debug,
    Test
}

public sealed record ProductBuildClassification(
    ProductBuildKind Kind,
    bool IsProductionBuild,
    bool ShowHeaderBuildBadge,
    string HeaderBuildBadgeText,
    string AboutStageLabel,
    string AboutVersionSummary)
{
#if DEBUG
    private const bool IsDebugConfiguration = true;
#else
    private const bool IsDebugConfiguration = false;
#endif

    public static ProductBuildClassification Current { get; } = Classify(
        isDebugBuild: IsDebugConfiguration,
        isQualificationBuild: InstallerUpdateFeedConfiguration.IsQualificationBuild,
        updateChannel: ProductInfo.UpdateChannel,
        displayVersion: ProductInfo.DisplayVersion,
        informationalVersion: ProductInfo.InformationalVersion);

    public static ProductBuildClassification Classify(
        bool isDebugBuild,
        bool isQualificationBuild,
        string? updateChannel,
        string? displayVersion,
        string? informationalVersion)
    {
        var normalizedDisplay = string.IsNullOrWhiteSpace(displayVersion)
            ? (string.IsNullOrWhiteSpace(informationalVersion) ? "unknown" : informationalVersion.Trim())
            : displayVersion.Trim();
        var normalizedChannel = (updateChannel ?? string.Empty).Trim();
        var hasValidVersion = ReleaseVersion.TryParse(informationalVersion, out var parsedVersion);
        var isPrerelease = hasValidVersion && parsedVersion!.IsDevelopment;
        var isStableChannel = string.Equals(normalizedChannel, "stable", StringComparison.Ordinal);
        var isDevelopmentChannel = string.Equals(normalizedChannel, "development", StringComparison.Ordinal);

        if (isDebugBuild)
        {
            var suffix = isQualificationBuild
                ? "QUAL DEBUG"
                : (isDevelopmentChannel || isPrerelease ? "DEV DEBUG" : "DEBUG");
            var stage = isQualificationBuild
                ? "QUALIFICATION DEBUG BUILD"
                : (isDevelopmentChannel || isPrerelease ? "DEVELOPMENT DEBUG BUILD" : "DEBUG BUILD");

            return new ProductBuildClassification(
                Kind: ProductBuildKind.Debug,
                IsProductionBuild: false,
                ShowHeaderBuildBadge: true,
                HeaderBuildBadgeText: $"{normalizedDisplay} · {suffix}",
                AboutStageLabel: stage,
                AboutVersionSummary: $"{normalizedDisplay} ({stage})");
        }

        if (isQualificationBuild)
        {
            const string stage = "QUALIFICATION BUILD";
            return new ProductBuildClassification(
                Kind: ProductBuildKind.Qualification,
                IsProductionBuild: false,
                ShowHeaderBuildBadge: true,
                HeaderBuildBadgeText: $"{normalizedDisplay} · QUAL",
                AboutStageLabel: stage,
                AboutVersionSummary: $"{normalizedDisplay} ({stage})");
        }

        if (isDevelopmentChannel || isPrerelease)
        {
            const string stage = "DEVELOPMENT BUILD";
            var badge = normalizedDisplay.Contains("-dev.", StringComparison.OrdinalIgnoreCase)
                ? normalizedDisplay
                : $"{normalizedDisplay} · DEV";

            return new ProductBuildClassification(
                Kind: ProductBuildKind.Development,
                IsProductionBuild: false,
                ShowHeaderBuildBadge: true,
                HeaderBuildBadgeText: badge,
                AboutStageLabel: stage,
                AboutVersionSummary: $"{normalizedDisplay} ({stage})");
        }

        if (isStableChannel && hasValidVersion)
        {
            const string stage = "STABLE RELEASE";
            return new ProductBuildClassification(
                Kind: ProductBuildKind.Production,
                IsProductionBuild: true,
                ShowHeaderBuildBadge: false,
                HeaderBuildBadgeText: string.Empty,
                AboutStageLabel: stage,
                AboutVersionSummary: $"{normalizedDisplay} ({stage})");
        }

        const string fallbackStage = "TEST BUILD";
        return new ProductBuildClassification(
            Kind: ProductBuildKind.Test,
            IsProductionBuild: false,
            ShowHeaderBuildBadge: true,
            HeaderBuildBadgeText: $"{normalizedDisplay} · TEST",
            AboutStageLabel: fallbackStage,
            AboutVersionSummary: $"{normalizedDisplay} ({fallbackStage})");
    }
}
