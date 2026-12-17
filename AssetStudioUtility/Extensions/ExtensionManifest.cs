#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Extensions;

/// <summary>
/// Execution isolation model declared by an extension package.
/// </summary>
/// <remarks>
/// Managed assembly load contexts are NOT a security sandbox. <see cref="TrustedInProcess"/>
/// executes inside the host address space with structured exception isolation only.
/// <see cref="IsolatedOutOfProcess"/> executes in a separate OS process with timeout and
/// resource enforcement via <see cref="IOutOfProcessExtensionRunner"/>.
/// </remarks>
public enum ExtensionIsolationMode
{
    TrustedInProcess = 0,
    IsolatedOutOfProcess = 1
}

/// <summary>
/// Fine-grained permissions an extension may request in its manifest.
/// </summary>
[Flags]
public enum ExtensionPermissions
{
    None = 0,
    ReadFiles = 1 << 0,
    WriteOutputFiles = 1 << 1,
    Network = 1 << 2,
    NativeInterop = 1 << 3
}

/// <summary>
/// Dependency declaration on another extension package.
/// </summary>
public sealed class ExtensionDependency
{
    public string Id { get; init; } = string.Empty;
    public string MinVersion { get; init; } = "1.0.0";
    public string? MaxVersion { get; init; }
}

/// <summary>
/// JSON-serializable capability declaration inside <see cref="ExtensionManifest"/>.
/// </summary>
public sealed class ExtensionManifestCapability
{
    public ExtensionCapabilityKind CapabilityKind { get; init; }
    public IReadOnlyList<string> FormatIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SupportedExtensions { get; init; } = Array.Empty<string>();
    public int Priority { get; init; }
    public string ApiVersion { get; init; } = ExtensionApiVersion.CurrentApiVersion.ToString();
    public bool IsReadOnly { get; init; } = true;
    public string? Description { get; init; }

    public bool TryToDescriptor(out ExtensionCapabilityDescriptor? descriptor, out string? error)
    {
        descriptor = null;
        error = null;

        if (!ExtensionApiVersion.TryParse(ApiVersion, out ExtensionApiVersion parsedVersion))
        {
            error = $"Capability '{CapabilityKind}' has invalid ApiVersion '{ApiVersion}'.";
            return false;
        }

        descriptor = new ExtensionCapabilityDescriptor(
            CapabilityKind,
            FormatIds ?? Array.Empty<string>(),
            SupportedExtensions ?? Array.Empty<string>(),
            Priority,
            parsedVersion,
            IsReadOnly,
            Description);
        return true;
    }
}

/// <summary>
/// JSON-serializable manifest describing an extension package, its API version requirements,
/// isolation mode, permissions, integrity digest, and declared capabilities.
/// </summary>
public sealed class ExtensionManifest
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = "1.0.0";
    public string MinApiVersion { get; init; } = ExtensionApiVersion.CurrentApiVersion.ToString();
    public string? MaxApiVersion { get; init; }
    public string EntryAssembly { get; init; } = string.Empty;
    public string EntryType { get; init; } = string.Empty;
    public ExtensionIsolationMode IsolationMode { get; init; } = ExtensionIsolationMode.IsolatedOutOfProcess;
    public IReadOnlyList<ExtensionDependency> Dependencies { get; init; } = Array.Empty<ExtensionDependency>();
    public IReadOnlyList<ExtensionManifestCapability> Capabilities { get; init; } = Array.Empty<ExtensionManifestCapability>();
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();
    public string Sha256 { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public string LicenseSpdx { get; init; } = string.Empty;

    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    public static ExtensionManifest FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("Extension manifest JSON cannot be null or empty.");
        }

        ExtensionManifest? parsed = JsonSerializer.Deserialize<ExtensionManifest>(json, SerializerOptions);
        if (parsed is null)
        {
            throw new InvalidDataException("Extension manifest JSON deserialized to null.");
        }

        return parsed;
    }

    public ExtensionPermissions GetParsedPermissions(out IReadOnlyList<string> unknownPermissions)
    {
        ExtensionPermissions result = ExtensionPermissions.None;
        List<string>? unknown = null;

        if (RequiredPermissions is not null)
        {
            for (int i = 0; i < RequiredPermissions.Count; i++)
            {
                string raw = RequiredPermissions[i];
                if (string.IsNullOrWhiteSpace(raw))
                {
                    unknown ??= new List<string>();
                    unknown.Add(raw ?? string.Empty);
                    continue;
                }

                if (Enum.TryParse<ExtensionPermissions>(raw.Trim(), ignoreCase: true, out ExtensionPermissions flag)
                    && flag != ExtensionPermissions.None
                    && Enum.IsDefined(flag))
                {
                    result |= flag;
                }
                else
                {
                    unknown ??= new List<string>();
                    unknown.Add(raw);
                }
            }
        }

        unknownPermissions = unknown is null ? Array.Empty<string>() : unknown;
        return result;
    }

    public bool HasDeclaredCapability(ExtensionCapabilityKind capabilityKind)
    {
        if (Capabilities is null || Capabilities.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < Capabilities.Count; i++)
        {
            if (Capabilities[i].CapabilityKind == capabilityKind)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Risk classification presented to users before enabling or running an extension.
/// </summary>
public enum ExtensionRiskLevel
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3
}

/// <summary>
/// Single permission/risk disclosure line item for user review.
/// </summary>
public sealed record ExtensionPermissionRiskItem(
    string Permission,
    ExtensionRiskLevel RiskLevel,
    string UserSummary);

/// <summary>
/// Human-readable permission and security risk report generated from an extension manifest.
/// </summary>
public sealed record ExtensionPermissionRiskReport(
    string ExtensionId,
    string ExtensionName,
    ExtensionIsolationMode IsolationMode,
    ExtensionRiskLevel OverallRiskLevel,
    IReadOnlyList<ExtensionPermissionRiskItem> Items,
    string Summary,
    bool RequiresExplicitUserConsent);

/// <summary>
/// Verification outcome returned by <see cref="ExtensionPackageVerifier"/> prior to loading or execution.
/// </summary>
public sealed record ExtensionPackageVerificationResult(
    bool IsValid,
    bool IsApiCompatible,
    bool IsIntegrityValid,
    IReadOnlyList<ExtensionDiagnostic> Diagnostics,
    ExtensionPermissionRiskReport RiskReport,
    ExtensionApiVersion? ParsedMinApiVersion,
    ExtensionApiVersion? ParsedMaxApiVersion);

/// <summary>
/// Verifies extension manifests, semantic-version API compatibility, SHA-256 package integrity,
/// and generates user-facing permission risk reports before any extension code is loaded.
/// </summary>
public static class ExtensionPackageVerifier
{
    public static string ComputeBytesSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeStreamSha256Hex(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ComputeStreamSha256Hex(stream);
    }

    /// <summary>
    /// Builds a structured permission and risk report suitable for presenting to the user
    /// prior to enabling an extension.
    /// </summary>
    public static ExtensionPermissionRiskReport BuildPermissionRiskReport(ExtensionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        ExtensionPermissions permissions = manifest.GetParsedPermissions(out IReadOnlyList<string> unknown);
        var items = new List<ExtensionPermissionRiskItem>();
        ExtensionRiskLevel highest = ExtensionRiskLevel.Low;

        if (manifest.IsolationMode == ExtensionIsolationMode.TrustedInProcess)
        {
            items.Add(new ExtensionPermissionRiskItem(
                "IsolationMode:TrustedInProcess",
                ExtensionRiskLevel.Medium,
                "Runs inside the host process (assembly load contexts are not a security sandbox; exception isolation only)."));
            highest = MaxRisk(highest, ExtensionRiskLevel.Medium);
        }
        else
        {
            items.Add(new ExtensionPermissionRiskItem(
                "IsolationMode:IsolatedOutOfProcess",
                ExtensionRiskLevel.Low,
                "Runs in a separate worker process with enforced timeout and resource budgets."));
        }

        if ((permissions & ExtensionPermissions.ReadFiles) != 0)
        {
            items.Add(new ExtensionPermissionRiskItem(
                nameof(ExtensionPermissions.ReadFiles),
                ExtensionRiskLevel.Low,
                "Reads asset or package files provided by the host."));
            highest = MaxRisk(highest, ExtensionRiskLevel.Low);
        }

        if ((permissions & ExtensionPermissions.WriteOutputFiles) != 0)
        {
            items.Add(new ExtensionPermissionRiskItem(
                nameof(ExtensionPermissions.WriteOutputFiles),
                ExtensionRiskLevel.Medium,
                "Writes exported or modified files within the scoped output directory."));
            highest = MaxRisk(highest, ExtensionRiskLevel.Medium);
        }

        if ((permissions & ExtensionPermissions.Network) != 0)
        {
            ExtensionRiskLevel level = manifest.IsolationMode == ExtensionIsolationMode.TrustedInProcess
                ? ExtensionRiskLevel.Critical
                : ExtensionRiskLevel.High;
            items.Add(new ExtensionPermissionRiskItem(
                nameof(ExtensionPermissions.Network),
                level,
                "Requests network access and may transmit or fetch external data."));
            highest = MaxRisk(highest, level);
        }

        if ((permissions & ExtensionPermissions.NativeInterop) != 0)
        {
            ExtensionRiskLevel level = manifest.IsolationMode == ExtensionIsolationMode.TrustedInProcess
                ? ExtensionRiskLevel.Critical
                : ExtensionRiskLevel.High;
            items.Add(new ExtensionPermissionRiskItem(
                nameof(ExtensionPermissions.NativeInterop),
                level,
                "Loads unmanaged native libraries outside managed memory safety guarantees."));
            highest = MaxRisk(highest, level);
        }

        for (int i = 0; i < unknown.Count; i++)
        {
            items.Add(new ExtensionPermissionRiskItem(
                $"Unknown:{unknown[i]}",
                ExtensionRiskLevel.High,
                $"Declares unrecognized permission '{unknown[i]}'."));
            highest = MaxRisk(highest, ExtensionRiskLevel.High);
        }

        bool requiresConsent = highest >= ExtensionRiskLevel.High
            || (manifest.IsolationMode == ExtensionIsolationMode.TrustedInProcess && permissions != ExtensionPermissions.None);

        string summary = $"{manifest.Name} ({manifest.Id}) requests {items.Count} privilege/isolation item(s); overall risk: {highest}.";
        return new ExtensionPermissionRiskReport(
            manifest.Id,
            manifest.Name,
            manifest.IsolationMode,
            highest,
            items,
            summary,
            requiresConsent);
    }

    /// <summary>
    /// Validates manifest schema, API compatibility, path safety, and optional SHA-256 package integrity
    /// before any extension assembly is loaded or executed.
    /// </summary>
    public static ExtensionPackageVerificationResult VerifyManifest(
        ExtensionManifest manifest,
        ExtensionApiVersion? hostApiVersion = null,
        string? packageRootDirectory = null,
        bool requireIntegrityCheck = true)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        ExtensionApiVersion effectiveHostApi = hostApiVersion ?? ExtensionApiVersion.CurrentApiVersion;
        var diagnostics = new List<ExtensionDiagnostic>();
        string? extId = string.IsNullOrWhiteSpace(manifest.Id) ? null : manifest.Id;

        if (manifest.SchemaVersion != ExtensionManifest.CurrentSchemaVersion)
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_SCHEMA",
                ExtensionDiagnosticSeverity.Error,
                $"Unsupported manifest schema version {manifest.SchemaVersion}. Expected {ExtensionManifest.CurrentSchemaVersion}.",
                extId));
        }

        if (!IsValidExtensionId(manifest.Id))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_ID",
                ExtensionDiagnosticSeverity.Error,
                $"Invalid extension Id '{manifest.Id}'. Use lowercase letters, digits, '.', '-', or '_'.",
                extId));
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_NAME",
                ExtensionDiagnosticSeverity.Error,
                "Extension Name is required.",
                extId));
        }

        if (!ExtensionApiVersion.TryParse(manifest.Version, out _))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_VERSION",
                ExtensionDiagnosticSeverity.Error,
                $"Invalid semantic extension Version '{manifest.Version}'.",
                extId));
        }

        if (string.IsNullOrWhiteSpace(manifest.Publisher))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_PUBLISHER",
                ExtensionDiagnosticSeverity.Error,
                "Extension Publisher is required.",
                extId));
        }

        if (string.IsNullOrWhiteSpace(manifest.LicenseSpdx))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_LICENSE",
                ExtensionDiagnosticSeverity.Error,
                "Extension LicenseSpdx identifier is required.",
                extId));
        }

        if (string.IsNullOrWhiteSpace(manifest.EntryType))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_ENTRY_TYPE",
                ExtensionDiagnosticSeverity.Error,
                "Extension EntryType is required.",
                extId));
        }

        if (!SafePathValidator.TryNormalizeRelativePath(manifest.EntryAssembly, out string normalizedEntryAssembly, out string? pathError))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_ENTRY_ASSEMBLY",
                ExtensionDiagnosticSeverity.Error,
                $"Invalid EntryAssembly path '{manifest.EntryAssembly}': {pathError}",
                extId));
            normalizedEntryAssembly = string.Empty;
        }

        if (manifest.Capabilities is null || manifest.Capabilities.Count == 0)
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_CAPABILITIES",
                ExtensionDiagnosticSeverity.Error,
                "Extension manifest must declare at least one capability.",
                extId));
        }
        else
        {
            for (int i = 0; i < manifest.Capabilities.Count; i++)
            {
                ExtensionManifestCapability cap = manifest.Capabilities[i];
                if (!cap.TryToDescriptor(out _, out string? capError))
                {
                    diagnostics.Add(new ExtensionDiagnostic(
                        "EXT_MANIFEST_CAPABILITY_INVALID",
                        ExtensionDiagnosticSeverity.Error,
                        capError ?? "Invalid capability descriptor.",
                        extId));
                }
            }
        }

        _ = manifest.GetParsedPermissions(out IReadOnlyList<string> unknownPermissions);
        for (int i = 0; i < unknownPermissions.Count; i++)
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_UNKNOWN_PERMISSION",
                ExtensionDiagnosticSeverity.Error,
                $"Unrecognized permission '{unknownPermissions[i]}' in manifest.",
                extId));
        }

        if (manifest.Dependencies is not null)
        {
            for (int i = 0; i < manifest.Dependencies.Count; i++)
            {
                ExtensionDependency dep = manifest.Dependencies[i];
                if (!IsValidExtensionId(dep.Id) || !ExtensionApiVersion.TryParse(dep.MinVersion, out ExtensionApiVersion depMin))
                {
                    diagnostics.Add(new ExtensionDiagnostic(
                        "EXT_MANIFEST_DEPENDENCY",
                        ExtensionDiagnosticSeverity.Error,
                        $"Invalid dependency declaration '{dep.Id}' ({dep.MinVersion}).",
                        extId));
                }
                else if (dep.MaxVersion is not null)
                {
                    if (!ExtensionApiVersion.TryParse(dep.MaxVersion, out ExtensionApiVersion depMax) || depMin > depMax)
                    {
                        diagnostics.Add(new ExtensionDiagnostic(
                            "EXT_MANIFEST_DEPENDENCY",
                            ExtensionDiagnosticSeverity.Error,
                            $"Invalid dependency MaxVersion '{dep.MaxVersion}' for '{dep.Id}'.",
                            extId));
                    }
                }
            }
        }

        // Semantic-version API compatibility check BEFORE loading/executing any extension code.
        bool apiCompatible = false;
        ExtensionApiVersion? parsedMinApi = null;
        ExtensionApiVersion? parsedMaxApi = null;

        bool minValid = ExtensionApiVersion.TryParse(manifest.MinApiVersion, out ExtensionApiVersion minApi);
        if (!minValid)
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_API_MIN_INVALID",
                ExtensionDiagnosticSeverity.Error,
                $"Invalid MinApiVersion '{manifest.MinApiVersion}'.",
                extId));
        }
        else
        {
            parsedMinApi = minApi;
        }

        bool maxValid = true;
        if (!string.IsNullOrWhiteSpace(manifest.MaxApiVersion))
        {
            if (!ExtensionApiVersion.TryParse(manifest.MaxApiVersion, out ExtensionApiVersion maxApi))
            {
                maxValid = false;
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_API_MAX_INVALID",
                    ExtensionDiagnosticSeverity.Error,
                    $"Invalid MaxApiVersion '{manifest.MaxApiVersion}'.",
                    extId));
            }
            else
            {
                parsedMaxApi = maxApi;
            }
        }

        if (minValid && maxValid)
        {
            apiCompatible = effectiveHostApi.IsCompatible(parsedMinApi!.Value, parsedMaxApi);
            if (!apiCompatible)
            {
                string range = parsedMaxApi.HasValue
                    ? $"[{parsedMinApi.Value}, {parsedMaxApi.Value}]"
                    : $">={parsedMinApi.Value} (major {parsedMinApi.Value.Major})";
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_API_INCOMPATIBLE",
                    ExtensionDiagnosticSeverity.Error,
                    $"Extension '{manifest.Id}' requires SDK API {range}, which is incompatible with host API {effectiveHostApi}.",
                    extId));
            }
        }

        // SHA-256 package integrity check.
        bool integrityValid = VerifyIntegrity(
            manifest,
            normalizedEntryAssembly,
            packageRootDirectory,
            requireIntegrityCheck,
            extId,
            diagnostics);

        ExtensionPermissionRiskReport riskReport = BuildPermissionRiskReport(manifest);

        bool hasErrors = false;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Severity == ExtensionDiagnosticSeverity.Error)
            {
                hasErrors = true;
                break;
            }
        }

        return new ExtensionPackageVerificationResult(
            IsValid: !hasErrors && apiCompatible && integrityValid,
            IsApiCompatible: apiCompatible,
            IsIntegrityValid: integrityValid,
            Diagnostics: diagnostics,
            RiskReport: riskReport,
            ParsedMinApiVersion: parsedMinApi,
            ParsedMaxApiVersion: parsedMaxApi);
    }

    private static bool VerifyIntegrity(
        ExtensionManifest manifest,
        string normalizedEntryAssembly,
        string? packageRootDirectory,
        bool requireIntegrityCheck,
        string? extId,
        List<ExtensionDiagnostic> diagnostics)
    {
        bool hasSha = !string.IsNullOrWhiteSpace(manifest.Sha256);
        if (!hasSha)
        {
            if (requireIntegrityCheck)
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_INTEGRITY_MISSING",
                    ExtensionDiagnosticSeverity.Error,
                    "Manifest Sha256 digest is required for package verification.",
                    extId));
                return false;
            }

            return true;
        }

        if (!IsValidSha256Hex(manifest.Sha256))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_INTEGRITY_FORMAT",
                ExtensionDiagnosticSeverity.Error,
                $"Manifest Sha256 '{manifest.Sha256}' is not a valid 64-character hexadecimal SHA-256 digest.",
                extId));
            return false;
        }

        if (string.IsNullOrWhiteSpace(packageRootDirectory) || string.IsNullOrEmpty(normalizedEntryAssembly))
        {
            if (requireIntegrityCheck)
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_INTEGRITY_UNVERIFIED",
                    ExtensionDiagnosticSeverity.Error,
                    "Cannot verify SHA-256 integrity without a valid package root directory and EntryAssembly path.",
                    extId));
                return false;
            }

            return true;
        }

        if (!SafePathValidator.TryResolveSafeOutputPath(
                packageRootDirectory,
                normalizedEntryAssembly,
                out string resolvedEntryPath,
                out string? resolveError))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_INTEGRITY_PATH_UNSAFE",
                ExtensionDiagnosticSeverity.Error,
                $"EntryAssembly path '{manifest.EntryAssembly}' failed path containment check: {resolveError}",
                extId));
            return false;
        }

        if (!File.Exists(resolvedEntryPath))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_INTEGRITY_FILE_MISSING",
                ExtensionDiagnosticSeverity.Error,
                $"EntryAssembly file '{resolvedEntryPath}' does not exist.",
                extId));
            return false;
        }

        string actualHex = ComputeFileSha256Hex(resolvedEntryPath);
        byte[] expectedBytes = Encoding.ASCII.GetBytes(manifest.Sha256.Trim().ToLowerInvariant());
        byte[] actualBytes = Encoding.ASCII.GetBytes(actualHex);

        if (expectedBytes.Length != actualBytes.Length
            || !CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_INTEGRITY_MISMATCH",
                ExtensionDiagnosticSeverity.Error,
                $"SHA-256 integrity mismatch for '{manifest.EntryAssembly}'. Expected {manifest.Sha256.Trim().ToLowerInvariant()}, actual {actualHex}.",
                extId));
            return false;
        }

        return true;
    }

    private static bool IsValidExtensionId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            return false;
        }

        if (id.StartsWith('.') || id.EndsWith('.') || id.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char ch in id)
        {
            bool ok = (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch is '.' or '-' or '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidSha256Hex(string hex)
    {
        string trimmed = hex.Trim();
        if (trimmed.Length != 64)
        {
            return false;
        }

        foreach (char ch in trimmed)
        {
            bool isHex = (ch >= '0' && ch <= '9')
                || (ch >= 'a' && ch <= 'f')
                || (ch >= 'A' && ch <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static ExtensionRiskLevel MaxRisk(ExtensionRiskLevel a, ExtensionRiskLevel b)
        => a >= b ? a : b;
}
