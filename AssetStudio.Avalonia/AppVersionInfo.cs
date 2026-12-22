using System;
using System.Reflection;

namespace AssetStudio.Avalonia;

/// <summary>
/// Resolves and formats the application's stamped display version from assembly metadata.
/// </summary>
internal static class AppVersionInfo
{
    public const string FallbackVersion = ExportBuildIdentity.FallbackVersion;

    public static string Version => GetVersion(typeof(AppVersionInfo).Assembly);

    public static string DisplayVersion => Version;

    public static string PrefixedDisplayVersion => $"v{Version}";

    public static ExportBuildIdentity BuildIdentity => ExportBuildIdentity.Resolve(typeof(AppVersionInfo).Assembly);

    public static string FullBuildVersion => BuildIdentity.DisplayVersion;

    public static string GetVersion(Assembly? assembly)
    {
        return assembly == null
            ? FallbackVersion
            : ExportBuildIdentity.Resolve(assembly).Version;
    }

    public static string ResolveVersion(string? informationalVersion, Version? assemblyVersion)
    {
        return ExportBuildIdentity.ResolveVersion(informationalVersion, assemblyVersion);
    }

    public static string? FormatInformationalVersion(string? informationalVersion)
    {
        return ExportBuildIdentity.FormatInformationalVersion(informationalVersion);
    }

    public static string? FormatAssemblyVersion(Version? assemblyVersion)
    {
        return ExportBuildIdentity.FormatAssemblyVersion(assemblyVersion);
    }

    public static string FormatPrefixedVersion(string? informationalVersion, Version? assemblyVersion = null)
    {
        return $"v{ResolveVersion(informationalVersion, assemblyVersion)}";
    }
}
