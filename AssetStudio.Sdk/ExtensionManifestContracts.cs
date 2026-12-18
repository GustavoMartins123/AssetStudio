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
/// resource enforcement.
/// </remarks>
public enum ExtensionIsolationMode
{
    /// <summary>Executes inside the host process with structured exception isolation only (requires explicit user consent).</summary>
    TrustedInProcess = 0,
    /// <summary>Executes inside a separate OS worker process with timeout, integrity, and resource enforcement.</summary>
    IsolatedOutOfProcess = 1
}

/// <summary>
/// Fine-grained permissions an extension may request in its manifest.
/// </summary>
[Flags]
public enum ExtensionPermissions
{
    /// <summary>No elevated permissions requested.</summary>
    None = 0,
    /// <summary>Permits reading asset or package files provided by the host.</summary>
    ReadFiles = 1 << 0,
    /// <summary>Permits writing exported or modified output within a scoped output directory.</summary>
    WriteOutputFiles = 1 << 1,
    /// <summary>Permits network access (high/critical risk; requires explicit user consent).</summary>
    Network = 1 << 2,
    /// <summary>Permits loading unmanaged native libraries (high/critical risk; requires explicit user consent).</summary>
    NativeInterop = 1 << 3
}

/// <summary>
/// Dependency declaration on another extension package.
/// </summary>
public sealed class ExtensionDependency
{
    /// <summary>Identifier of the required extension package.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Inclusive minimum semantic version of the required dependency.</summary>
    public string MinVersion { get; init; } = "1.0.0";

    /// <summary>Optional inclusive maximum semantic version of the required dependency.</summary>
    public string? MaxVersion { get; init; }
}

/// <summary>
/// JSON-serializable capability declaration inside <see cref="ExtensionManifest"/>.
/// </summary>
public sealed class ExtensionManifestCapability
{
    /// <summary>Category of capability declared by the extension.</summary>
    public ExtensionCapabilityKind CapabilityKind { get; init; }

    /// <summary>Format identifiers supported by this capability.</summary>
    public IReadOnlyList<string> FormatIds { get; init; } = Array.Empty<string>();

    /// <summary>File extensions associated with this capability.</summary>
    public IReadOnlyList<string> SupportedExtensions { get; init; } = Array.Empty<string>();

    /// <summary>Resolution priority used when multiple extensions match a capability and format.</summary>
    public int Priority { get; init; }

    /// <summary>Semantic SDK API version targeted by this capability.</summary>
    public string ApiVersion { get; init; } = ExtensionApiVersion.CurrentApiVersion.ToString();

    /// <summary>Indicates whether this capability only performs read-only operations.</summary>
    public bool IsReadOnly { get; init; } = true;

    /// <summary>Optional human-readable summary of the capability.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// Converts this manifest capability into a validated runtime <see cref="ExtensionCapabilityDescriptor"/>.
    /// </summary>
    /// <param name="descriptor">Resulting capability descriptor when conversion succeeds.</param>
    /// <param name="error">Validation error message when conversion fails.</param>
    /// <returns><see langword="true"/> if conversion succeeded; otherwise <see langword="false"/>.</returns>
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
/// isolation mode, permissions, integrity digests, provenance metadata, and declared capabilities.
/// </summary>
public sealed class ExtensionManifest
{
    /// <summary>Current supported manifest schema version.</summary>
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    /// <summary>Manifest schema version; must equal <see cref="CurrentSchemaVersion"/>.</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Unique lowercase extension identifier using ASCII letters, digits, '.', '-', or '_'.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Human-readable display name of the extension.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Semantic version of the extension package.</summary>
    public string Version { get; init; } = "1.0.0";

    /// <summary>Inclusive minimum AssetStudio SDK API version required by the extension.</summary>
    public string MinApiVersion { get; init; } = ExtensionApiVersion.CurrentApiVersion.ToString();

    /// <summary>Optional inclusive maximum AssetStudio SDK API version supported by the extension.</summary>
    public string? MaxApiVersion { get; init; }

    /// <summary>Relative path within the package directory to the entry assembly DLL.</summary>
    public string EntryAssembly { get; init; } = string.Empty;

    /// <summary>Namespace-qualified CLR type name implementing <see cref="IAssetStudioExtension"/>.</summary>
    public string EntryType { get; init; } = string.Empty;

    /// <summary>Execution isolation model declared by the extension.</summary>
    public ExtensionIsolationMode IsolationMode { get; init; } = ExtensionIsolationMode.IsolatedOutOfProcess;

    /// <summary>Optional dependencies on other extension packages.</summary>
    public IReadOnlyList<ExtensionDependency> Dependencies { get; init; } = Array.Empty<ExtensionDependency>();

    /// <summary>Capabilities declared by the extension; at least one capability is required.</summary>
    public IReadOnlyList<ExtensionManifestCapability> Capabilities { get; init; } = Array.Empty<ExtensionManifestCapability>();

    /// <summary>Names of <see cref="ExtensionPermissions"/> flags required by the extension.</summary>
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();

    /// <summary>64-character lowercase hexadecimal SHA-256 digest of <see cref="EntryAssembly"/>.</summary>
    public string Sha256 { get; init; } = string.Empty;

    /// <summary>Optional map of relative package file paths to 64-character hexadecimal SHA-256 digests.</summary>
    public IReadOnlyDictionary<string, string>? FileHashes { get; init; }

    /// <summary>Publisher name displayed during verification and consent review.</summary>
    public string Publisher { get; init; } = string.Empty;

    /// <summary>SPDX license identifier for the extension package (for example, <c>MIT</c>).</summary>
    public string LicenseSpdx { get; init; } = string.Empty;

    /// <summary>Optional absolute <c>https</c>, <c>http</c>, or <c>urn</c> provenance URI.</summary>
    public string? ProvenanceUri { get; init; }

    /// <summary>Optional detached package signature value.</summary>
    public string? Signature { get; init; }

    /// <summary>Optional algorithm identifier for <see cref="Signature"/>.</summary>
    public string? SignatureAlgorithm { get; init; }

    /// <summary>Optional list of relative subpaths restricting read operations under an allowed read root.</summary>
    public IReadOnlyList<string>? AllowedReadSubpaths { get; init; }

    /// <summary>Optional list of relative subpaths restricting write operations under a scoped output root.</summary>
    public IReadOnlyList<string>? AllowedWriteSubpaths { get; init; }

    /// <summary>Serializes this manifest to indented JSON using canonical SDK serialization options.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    /// <summary>Deserializes an <see cref="ExtensionManifest"/> from JSON text.</summary>
    /// <param name="json">Manifest JSON content.</param>
    /// <returns>The deserialized manifest instance.</returns>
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

    /// <summary>
    /// Parses <see cref="RequiredPermissions"/> into a combined <see cref="ExtensionPermissions"/> bitmask
    /// and returns any unrecognized permission names.
    /// </summary>
    /// <param name="unknownPermissions">Receives any permission entries that do not match known <see cref="ExtensionPermissions"/> flags.</param>
    /// <returns>Combined parsed permissions bitmask.</returns>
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

    /// <summary>Returns <see langword="true"/> when this manifest declares all flags specified in <paramref name="permission"/>.</summary>
    public bool HasPermission(ExtensionPermissions permission)
    {
        if (permission == ExtensionPermissions.None)
        {
            return true;
        }

        ExtensionPermissions declared = GetParsedPermissions(out _);
        return (declared & permission) == permission;
    }

    /// <summary>Returns <see langword="true"/> when this manifest declares at least one capability of <paramref name="capabilityKind"/>.</summary>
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
    /// <summary>Minimal privilege footprint (for example, isolated out-of-process read-only extension).</summary>
    Low = 0,
    /// <summary>Moderate risk (for example, scoped file writes or trusted in-process execution).</summary>
    Medium = 1,
    /// <summary>Elevated risk (for example, network or native interop in an isolated worker, or unrecognized permissions).</summary>
    High = 2,
    /// <summary>Critical risk (for example, network or native interop inside the host process).</summary>
    Critical = 3
}

/// <summary>
/// Single permission/risk disclosure line item for user review.
/// </summary>
/// <param name="Permission">Permission or isolation label evaluated.</param>
/// <param name="RiskLevel">Risk level assigned to this item.</param>
/// <param name="UserSummary">Human-readable risk explanation for user review.</param>
public sealed record ExtensionPermissionRiskItem(
    string Permission,
    ExtensionRiskLevel RiskLevel,
    string UserSummary);

/// <summary>
/// Human-readable permission and security risk report generated from an extension manifest.
/// </summary>
/// <param name="ExtensionId">Identifier of the evaluated extension.</param>
/// <param name="ExtensionName">Display name of the evaluated extension.</param>
/// <param name="IsolationMode">Declared isolation mode.</param>
/// <param name="OverallRiskLevel">Highest risk level across all evaluated items.</param>
/// <param name="Items">Individual permission and isolation risk disclosures.</param>
/// <param name="Summary">Single-line summary of the risk evaluation.</param>
/// <param name="RequiresExplicitUserConsent">Whether explicit user consent is required before enabling or running.</param>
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
/// <param name="IsValid">True when manifest schema, API compatibility, and integrity checks all passed without error diagnostics.</param>
/// <param name="IsApiCompatible">True when the manifest API range is compatible with the host SDK API version.</param>
/// <param name="IsIntegrityValid">True when SHA-256 verification passed (or was skipped when not required).</param>
/// <param name="Diagnostics">Structured diagnostics produced during verification.</param>
/// <param name="RiskReport">Permission and isolation risk report computed from the manifest.</param>
/// <param name="ParsedMinApiVersion">Parsed minimum API version, when valid.</param>
/// <param name="ParsedMaxApiVersion">Parsed optional maximum API version, when present and valid.</param>
public sealed record ExtensionPackageVerificationResult(
    bool IsValid,
    bool IsApiCompatible,
    bool IsIntegrityValid,
    IReadOnlyList<ExtensionDiagnostic> Diagnostics,
    ExtensionPermissionRiskReport RiskReport,
    ExtensionApiVersion? ParsedMinApiVersion,
    ExtensionApiVersion? ParsedMaxApiVersion);

/// <summary>
/// Verifies extension manifests, semantic-version API compatibility, package-wide SHA-256 integrity,
/// scoped filesystem permission boundaries, and generates user-facing permission risk reports
/// before any extension code is loaded.
/// </summary>
public static class ExtensionPackageVerifier
{
    /// <summary>Computes the lowercase 64-character hexadecimal SHA-256 digest of <paramref name="data"/>.</summary>
    public static string ComputeBytesSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Computes the lowercase 64-character hexadecimal SHA-256 digest of <paramref name="stream"/>.</summary>
    public static string ComputeStreamSha256Hex(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Computes the lowercase 64-character hexadecimal SHA-256 digest of the file at <paramref name="filePath"/>.</summary>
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
    /// Checks whether <paramref name="manifest"/> declares the required <paramref name="permission"/>.
    /// </summary>
    public static bool VerifyPermission(
        ExtensionManifest manifest,
        ExtensionPermissions permission,
        out ExtensionDiagnostic? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        diagnostic = null;

        if (permission == ExtensionPermissions.None || manifest.HasPermission(permission))
        {
            return true;
        }

        diagnostic = new ExtensionDiagnostic(
            "EXT_PERMISSION_DENIED",
            ExtensionDiagnosticSeverity.Error,
            $"Extension '{manifest.Id}' does not declare required permission '{permission}' in its manifest.",
            string.IsNullOrWhiteSpace(manifest.Id) ? null : manifest.Id);
        return false;
    }

    /// <summary>
    /// Enforces <see cref="ExtensionPermissions.WriteOutputFiles"/>, canonical containment within
    /// <paramref name="scopedOutputRoot"/>, and optional <see cref="ExtensionManifest.AllowedWriteSubpaths"/>.
    /// </summary>
    public static bool VerifyScopedWritePath(
        ExtensionManifest manifest,
        string? scopedOutputRoot,
        string? relativeTargetPath,
        out string resolvedFullPath,
        out ExtensionDiagnostic? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        resolvedFullPath = string.Empty;
        diagnostic = null;
        string? extId = string.IsNullOrWhiteSpace(manifest.Id) ? null : manifest.Id;

        if (!VerifyPermission(manifest, ExtensionPermissions.WriteOutputFiles, out diagnostic))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(scopedOutputRoot))
        {
            diagnostic = new ExtensionDiagnostic(
                "EXT_SCOPE_MISSING",
                ExtensionDiagnosticSeverity.Error,
                $"Extension '{manifest.Id}' cannot write output without a ScopedOutputRoot boundary.",
                extId);
            return false;
        }

        if (!SdkPathSecurity.TryNormalizeRelativePath(relativeTargetPath, allowDirectory: false, out string normalizedRel, out string? normErr)
            || !SdkPathSecurity.TryResolveContainedPath(scopedOutputRoot, normalizedRel, out resolvedFullPath, out normErr))
        {
            diagnostic = new ExtensionDiagnostic(
                "EXT_PATH_TRAVERSAL_DENIED",
                ExtensionDiagnosticSeverity.Error,
                $"Write target '{relativeTargetPath}' was rejected for extension '{manifest.Id}': {normErr}",
                extId);
            return false;
        }

        if (manifest.AllowedWriteSubpaths is { Count: > 0 }
            && !MatchesAllowedSubpath(normalizedRel, manifest.AllowedWriteSubpaths))
        {
            diagnostic = new ExtensionDiagnostic(
                "EXT_SUBPATH_DENIED",
                ExtensionDiagnosticSeverity.Error,
                $"Write target '{normalizedRel}' is outside AllowedWriteSubpaths declared by extension '{manifest.Id}'.",
                extId);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Enforces <see cref="ExtensionPermissions.ReadFiles"/>, optional root containment,
    /// and optional <see cref="ExtensionManifest.AllowedReadSubpaths"/>.
    /// </summary>
    public static bool VerifyScopedReadPath(
        ExtensionManifest manifest,
        string? allowedReadRoot,
        string? filePath,
        out string resolvedFullPath,
        out ExtensionDiagnostic? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        resolvedFullPath = string.Empty;
        diagnostic = null;
        string? extId = string.IsNullOrWhiteSpace(manifest.Id) ? null : manifest.Id;

        if (!VerifyPermission(manifest, ExtensionPermissions.ReadFiles, out diagnostic))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(filePath) || SdkPathSecurity.ContainsDisallowedControlCharacters(filePath))
        {
            diagnostic = new ExtensionDiagnostic(
                "EXT_PATH_INVALID",
                ExtensionDiagnosticSeverity.Error,
                $"Read path is empty or contains disallowed characters for extension '{manifest.Id}'.",
                extId);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(allowedReadRoot))
        {
            string normalizedRel;
            if (Path.IsPathRooted(filePath))
            {
                if (!SdkPathSecurity.TryValidateTargetWithinRoot(allowedReadRoot, filePath, out string? fullResolved, out string? containmentErr))
                {
                    diagnostic = new ExtensionDiagnostic(
                        "EXT_PATH_TRAVERSAL_DENIED",
                        ExtensionDiagnosticSeverity.Error,
                        $"Read target '{filePath}' escapes allowed root for extension '{manifest.Id}': {containmentErr}",
                        extId);
                    return false;
                }

                resolvedFullPath = fullResolved;
                string rel = Path.GetRelativePath(Path.GetFullPath(allowedReadRoot), fullResolved).Replace('\\', '/');
                normalizedRel = rel;
            }
            else
            {
                if (!SdkPathSecurity.TryNormalizeRelativePath(filePath, allowDirectory: false, out normalizedRel, out string? relErr)
                    || !SdkPathSecurity.TryResolveContainedPath(allowedReadRoot, normalizedRel, out resolvedFullPath, out relErr))
                {
                    diagnostic = new ExtensionDiagnostic(
                        "EXT_PATH_TRAVERSAL_DENIED",
                        ExtensionDiagnosticSeverity.Error,
                        $"Read target '{filePath}' failed containment check for extension '{manifest.Id}': {relErr}",
                        extId);
                    return false;
                }
            }

            if (manifest.AllowedReadSubpaths is { Count: > 0 }
                && !MatchesAllowedSubpath(normalizedRel, manifest.AllowedReadSubpaths))
            {
                diagnostic = new ExtensionDiagnostic(
                    "EXT_SUBPATH_DENIED",
                    ExtensionDiagnosticSeverity.Error,
                    $"Read target '{normalizedRel}' is outside AllowedReadSubpaths declared by extension '{manifest.Id}'.",
                    extId);
                return false;
            }

            return true;
        }

        try
        {
            resolvedFullPath = Path.GetFullPath(filePath);
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = new ExtensionDiagnostic(
                "EXT_PATH_INVALID",
                ExtensionDiagnosticSeverity.Error,
                $"Invalid read path '{filePath}' for extension '{manifest.Id}': {ex.Message}",
                extId);
            return false;
        }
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
    /// Validates manifest schema, API compatibility, path safety, subpath allowlists, provenance,
    /// and package-wide SHA-256 integrity before any extension assembly is loaded or executed.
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

        if (!string.IsNullOrWhiteSpace(manifest.ProvenanceUri))
        {
            if (!Uri.TryCreate(manifest.ProvenanceUri.Trim(), UriKind.Absolute, out Uri? parsedUri)
                || (parsedUri.Scheme != Uri.UriSchemeHttps
                    && parsedUri.Scheme != Uri.UriSchemeHttp
                    && !string.Equals(parsedUri.Scheme, "urn", StringComparison.OrdinalIgnoreCase)))
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_MANIFEST_PROVENANCE",
                    ExtensionDiagnosticSeverity.Error,
                    $"Invalid ProvenanceUri '{manifest.ProvenanceUri}'. Expected an absolute https, http, or urn URI.",
                    extId));
            }
        }

        if (string.IsNullOrWhiteSpace(manifest.EntryType))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_ENTRY_TYPE",
                ExtensionDiagnosticSeverity.Error,
                "Extension EntryType is required.",
                extId));
        }

        if (!SdkPathSecurity.TryNormalizeRelativePath(manifest.EntryAssembly, allowDirectory: false, out string normalizedEntryAssembly, out string? pathError))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_MANIFEST_ENTRY_ASSEMBLY",
                ExtensionDiagnosticSeverity.Error,
                $"Invalid EntryAssembly path '{manifest.EntryAssembly}': {pathError}",
                extId));
            normalizedEntryAssembly = string.Empty;
        }

        ValidateAllowedSubpathList(manifest.AllowedReadSubpaths, nameof(manifest.AllowedReadSubpaths), extId, diagnostics);
        ValidateAllowedSubpathList(manifest.AllowedWriteSubpaths, nameof(manifest.AllowedWriteSubpaths), extId, diagnostics);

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

        // Package-wide SHA-256 integrity check (EntryAssembly + FileHashes).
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
        bool entryOk = VerifyEntryAssemblyIntegrity(
            manifest,
            normalizedEntryAssembly,
            packageRootDirectory,
            requireIntegrityCheck,
            extId,
            diagnostics);

        bool fileHashesOk = VerifyPackageFileHashes(
            manifest,
            normalizedEntryAssembly,
            packageRootDirectory,
            requireIntegrityCheck,
            extId,
            diagnostics);

        return entryOk && fileHashesOk;
    }

    private static bool VerifyEntryAssemblyIntegrity(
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

        if (!SdkPathSecurity.TryResolveContainedPath(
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
        if (!FixedTimeEqualsSha256(manifest.Sha256, actualHex))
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

    private static bool VerifyPackageFileHashes(
        ExtensionManifest manifest,
        string normalizedEntryAssembly,
        string? packageRootDirectory,
        bool requireIntegrityCheck,
        string? extId,
        List<ExtensionDiagnostic> diagnostics)
    {
        if (manifest.FileHashes is null || manifest.FileHashes.Count == 0)
        {
            return true;
        }

        bool allValid = true;
        foreach (KeyValuePair<string, string> kvp in manifest.FileHashes)
        {
            if (!SdkPathSecurity.TryNormalizeRelativePath(kvp.Key, allowDirectory: false, out string normalizedRel, out string? pathErr))
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_INTEGRITY_PATH_UNSAFE",
                    ExtensionDiagnosticSeverity.Error,
                    $"FileHashes entry '{kvp.Key}' is not a safe relative path: {pathErr}",
                    extId));
                allValid = false;
                continue;
            }

            if (string.IsNullOrWhiteSpace(kvp.Value) || !IsValidSha256Hex(kvp.Value))
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_INTEGRITY_FORMAT",
                    ExtensionDiagnosticSeverity.Error,
                    $"FileHashes digest for '{kvp.Key}' is not a valid 64-character hexadecimal SHA-256 digest.",
                    extId));
                allValid = false;
                continue;
            }

            if (!string.IsNullOrEmpty(normalizedEntryAssembly)
                && string.Equals(normalizedRel, normalizedEntryAssembly, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(manifest.Sha256)
                && IsValidSha256Hex(manifest.Sha256)
                && !FixedTimeEqualsSha256(manifest.Sha256, kvp.Value))
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_INTEGRITY_MISMATCH",
                    ExtensionDiagnosticSeverity.Error,
                    $"FileHashes entry for '{kvp.Key}' conflicts with manifest Sha256 for EntryAssembly.",
                    extId));
                allValid = false;
                continue;
            }

            if (string.IsNullOrWhiteSpace(packageRootDirectory))
            {
                if (requireIntegrityCheck)
                {
                    diagnostics.Add(new ExtensionDiagnostic(
                        "EXT_INTEGRITY_UNVERIFIED",
                        ExtensionDiagnosticSeverity.Error,
                        $"Cannot verify FileHashes entry '{kvp.Key}' without a valid package root directory.",
                        extId));
                    allValid = false;
                }
                continue;
            }

            if (!SdkPathSecurity.TryResolveContainedPath(packageRootDirectory, normalizedRel, out string resolvedFile, out string? resolveErr))
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_INTEGRITY_PATH_UNSAFE",
                    ExtensionDiagnosticSeverity.Error,
                    $"FileHashes path '{kvp.Key}' failed path containment check: {resolveErr}",
                    extId));
                allValid = false;
                continue;
            }

            if (!File.Exists(resolvedFile))
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_INTEGRITY_FILE_MISSING",
                    ExtensionDiagnosticSeverity.Error,
                    $"Package file '{kvp.Key}' listed in FileHashes does not exist.",
                    extId));
                allValid = false;
                continue;
            }

            string actualHex = ComputeFileSha256Hex(resolvedFile);
            if (!FixedTimeEqualsSha256(kvp.Value, actualHex))
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_INTEGRITY_MISMATCH",
                    ExtensionDiagnosticSeverity.Error,
                    $"SHA-256 integrity mismatch for package file '{kvp.Key}'. Expected {kvp.Value.Trim().ToLowerInvariant()}, actual {actualHex}.",
                    extId));
                allValid = false;
            }
        }

        return allValid;
    }

    private static void ValidateAllowedSubpathList(
        IReadOnlyList<string>? subpaths,
        string fieldName,
        string? extId,
        List<ExtensionDiagnostic> diagnostics)
    {
        if (subpaths is null || subpaths.Count == 0)
        {
            return;
        }

        for (int i = 0; i < subpaths.Count; i++)
        {
            if (!SdkPathSecurity.TryNormalizeRelativePath(subpaths[i], allowDirectory: true, out _, out string? error))
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_MANIFEST_UNSAFE_SUBPATH",
                    ExtensionDiagnosticSeverity.Error,
                    $"Invalid {fieldName} entry '{subpaths[i]}': {error}",
                    extId));
            }
        }
    }

    private static bool MatchesAllowedSubpath(string normalizedRelativeFile, IReadOnlyList<string> allowedSubpaths)
    {
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < allowedSubpaths.Count; i++)
        {
            if (!SdkPathSecurity.TryNormalizeRelativePath(allowedSubpaths[i], allowDirectory: true, out string prefix, out _))
            {
                continue;
            }

            if (string.Equals(normalizedRelativeFile, prefix, cmp))
            {
                return true;
            }

            if (normalizedRelativeFile.Length > prefix.Length
                && normalizedRelativeFile.StartsWith(prefix, cmp)
                && normalizedRelativeFile[prefix.Length] == '/')
            {
                return true;
            }
        }

        return false;
    }

    private static bool FixedTimeEqualsSha256(string expectedHex, string actualHex)
    {
        byte[] expectedBytes = Encoding.ASCII.GetBytes(expectedHex.Trim().ToLowerInvariant());
        byte[] actualBytes = Encoding.ASCII.GetBytes(actualHex.Trim().ToLowerInvariant());
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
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

internal static class SdkPathSecurity
{
    internal static bool ContainsDisallowedControlCharacters(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (ch < 0x20 || ch == 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryNormalizeRelativePath(
        string? relativePath,
        bool allowDirectory,
        out string normalizedPosixPath,
        out string? error)
    {
        normalizedPosixPath = string.Empty;
        error = null;

        if (string.IsNullOrEmpty(relativePath))
        {
            error = "Relative path cannot be null or empty.";
            return false;
        }

        if (ContainsDisallowedControlCharacters(relativePath))
        {
            error = "Relative path contains NUL or control characters.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "Relative path cannot be whitespace.";
            return false;
        }

        if (relativePath != relativePath.Trim())
        {
            error = $"Relative path '{relativePath}' cannot have leading or trailing whitespace.";
            return false;
        }

        if (relativePath.StartsWith(@"\\", StringComparison.Ordinal)
            || relativePath.StartsWith("//", StringComparison.Ordinal)
            || relativePath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || relativePath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            error = $"Relative path '{relativePath}' cannot use UNC or extended device prefixes.";
            return false;
        }

        if (relativePath.IndexOf(':') >= 0)
        {
            error = $"Relative path '{relativePath}' cannot contain drive letters or colons.";
            return false;
        }

        if (relativePath.StartsWith('/')
            || relativePath.StartsWith('\\')
            || Path.IsPathRooted(relativePath)
            || Path.IsPathFullyQualified(relativePath))
        {
            error = $"Relative path '{relativePath}' must not be rooted or drive-qualified.";
            return false;
        }

        string candidate = relativePath.Replace('\\', '/');
        if (candidate.EndsWith('/'))
        {
            if (!allowDirectory)
            {
                error = $"Relative path '{relativePath}' must point to a file, not a directory.";
                return false;
            }

            candidate = candidate.TrimEnd('/');
            if (candidate.Length == 0)
            {
                error = "Relative path cannot be empty.";
                return false;
            }
        }

        string[] segments = candidate.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length == 0)
            {
                error = $"Relative path '{relativePath}' contains an empty path segment.";
                return false;
            }

            if (seg is "." or "..")
            {
                error = $"Relative path '{relativePath}' contains disallowed traversal segment '{seg}'.";
                return false;
            }

            if (seg != seg.Trim() || seg.EndsWith('.'))
            {
                error = $"Relative path '{relativePath}' contains an invalid segment '{seg}'.";
                return false;
            }

            foreach (char ch in seg)
            {
                if (ch < 0x20 || ch == 0x7F || ch is '<' or '>' or ':' or '"' or '|' or '?' or '*')
                {
                    error = $"Relative path '{relativePath}' contains invalid character '{ch}'.";
                    return false;
                }
            }

            if (IsWindowsReservedDeviceName(seg))
            {
                error = $"Relative path '{relativePath}' contains reserved Windows device name '{seg}'.";
                return false;
            }
        }

        normalizedPosixPath = string.Join('/', segments);
        return true;
    }

    internal static bool TryResolveContainedPath(
        string rootDirectory,
        string normalizedRelativePosix,
        out string resolvedFullPath,
        out string? error)
    {
        resolvedFullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rootDirectory) || ContainsDisallowedControlCharacters(rootDirectory))
        {
            error = "Root directory is required and cannot contain control characters.";
            return false;
        }

        string fullRoot;
        string candidate;
        try
        {
            fullRoot = NormalizeDirectoryPath(Path.GetFullPath(rootDirectory));
            string relNative = normalizedRelativePosix.Replace('/', Path.DirectorySeparatorChar);
            candidate = NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(fullRoot, relNative)));
        }
        catch (Exception ex)
        {
            error = $"Failed to resolve path '{normalizedRelativePosix}': {ex.Message}";
            return false;
        }

        if (!TryValidateTargetWithinRoot(fullRoot, candidate, out resolvedFullPath, out error))
        {
            return false;
        }

        return true;
    }

    internal static bool TryValidateTargetWithinRoot(
        string rootDirectory,
        string targetPath,
        out string resolvedFullPath,
        out string? error)
    {
        resolvedFullPath = string.Empty;
        error = null;

        string fullRoot;
        string fullTarget;
        try
        {
            fullRoot = NormalizeDirectoryPath(Path.GetFullPath(rootDirectory));
            fullTarget = NormalizeDirectoryPath(Path.GetFullPath(targetPath));
        }
        catch (Exception ex)
        {
            error = $"Invalid path syntax: {ex.Message}";
            return false;
        }

        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        if (!fullTarget.StartsWith(rootPrefix, cmp))
        {
            error = $"Target path '{targetPath}' escapes root directory '{fullRoot}'.";
            return false;
        }

        // Check existing path components for symbolic links or junctions that escape root.
        string relativePart = fullTarget.Substring(rootPrefix.Length);
        string[] parts = relativePart.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        string current = fullRoot;
        for (int i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            if (!TryCheckNoSymlinkEscape(current, rootPrefix, fullRoot, cmp, out error))
            {
                return false;
            }
        }

        resolvedFullPath = fullTarget;
        return true;
    }

    private static bool TryCheckNoSymlinkEscape(
        string entryPath,
        string rootPrefix,
        string fullRoot,
        StringComparison cmp,
        out string? error)
    {
        error = null;
        FileSystemInfo? info = null;
        if (File.Exists(entryPath))
        {
            info = new FileInfo(entryPath);
        }
        else if (Directory.Exists(entryPath))
        {
            info = new DirectoryInfo(entryPath);
        }

        if (info is null || string.IsNullOrEmpty(info.LinkTarget))
        {
            return true;
        }

        try
        {
            FileSystemInfo? finalTarget = info.ResolveLinkTarget(returnFinalTarget: true);
            if (finalTarget is null)
            {
                error = $"Blocked unresolvable symbolic link at '{entryPath}'.";
                return false;
            }

            string resolved = NormalizeDirectoryPath(Path.GetFullPath(finalTarget.FullName));
            if (!string.Equals(resolved, fullRoot, cmp) && !resolved.StartsWith(rootPrefix, cmp))
            {
                error = $"Blocked symbolic link escape from '{entryPath}' to '{resolved}'.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Blocked symbolic link resolution failure at '{entryPath}': {ex.Message}";
            return false;
        }
    }

    private static string NormalizeDirectoryPath(string fullPath)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        return trimmed.Length == 0 ? fullPath : trimmed;
    }

    private static bool IsWindowsReservedDeviceName(string segment)
    {
        int dotIndex = segment.IndexOf('.');
        ReadOnlySpan<char> stem = (dotIndex >= 0 ? segment.AsSpan(0, dotIndex) : segment.AsSpan()).Trim();
        if (stem.Length < 3 || stem.Length > 4)
        {
            return false;
        }

        if (stem.Length == 3)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        char last = stem[3];
        bool isDeviceDigit = (last >= '1' && last <= '9') || last is '\u00B9' or '\u00B2' or '\u00B3';
        if (!isDeviceDigit)
        {
            return false;
        }

        ReadOnlySpan<char> prefix = stem.Slice(0, 3);
        return prefix.Equals("COM", StringComparison.OrdinalIgnoreCase)
            || prefix.Equals("LPT", StringComparison.OrdinalIgnoreCase);
    }
}
