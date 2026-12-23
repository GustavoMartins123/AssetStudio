#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Extensions;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class PluginCapabilityItemViewModel
    {
        public PluginCapabilityItemViewModel(ExtensionCapabilityDescriptor descriptor)
        {
            UnderlyingDescriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
            FormatIdsText = descriptor.FormatIds is { Count: > 0 }
                ? string.Join(", ", descriptor.FormatIds)
                : "—";
            ExtensionsText = descriptor.SupportedExtensions is { Count: > 0 }
                ? string.Join(", ", descriptor.SupportedExtensions)
                : "—";
            PriorityText = descriptor.Priority.ToString(CultureInfo.InvariantCulture);
            ReadOnlyText = descriptor.IsReadOnly ? "Read-Only" : "Read/Write";
            ApiVersion = descriptor.ApiVersion.ToString();
            Description = string.IsNullOrWhiteSpace(descriptor.Description) ? "—" : descriptor.Description!;
        }

        public ExtensionCapabilityDescriptor UnderlyingDescriptor { get; }
        public ExtensionCapabilityKind CapabilityKind => UnderlyingDescriptor.CapabilityKind;
        public string Kind => UnderlyingDescriptor.CapabilityKind.ToString();
        public string FormatIdsText { get; }
        public string ExtensionsText { get; }
        public int Priority => UnderlyingDescriptor.Priority;
        public string PriorityText { get; }
        public bool IsReadOnly => UnderlyingDescriptor.IsReadOnly;
        public string ReadOnlyText { get; }
        public string ApiVersion { get; }
        public string Description { get; }
    }

    public sealed class PluginPermissionRiskItemViewModel
    {
        public PluginPermissionRiskItemViewModel(ExtensionPermissionRiskItem item)
        {
            UnderlyingItem = item ?? throw new ArgumentNullException(nameof(item));
            RiskBadge = FormatRiskBadge(item.RiskLevel);
        }

        public ExtensionPermissionRiskItem UnderlyingItem { get; }
        public string Permission => UnderlyingItem.Permission;
        public ExtensionRiskLevel RiskLevel => UnderlyingItem.RiskLevel;
        public string RiskBadge { get; }
        public string UserSummary => UnderlyingItem.UserSummary;

        internal static string FormatRiskBadge(ExtensionRiskLevel level) => level switch
        {
            ExtensionRiskLevel.Low => "Low",
            ExtensionRiskLevel.Medium => "Medium",
            ExtensionRiskLevel.High => "High",
            ExtensionRiskLevel.Critical => "Critical",
            _ => level.ToString()
        };
    }

    public sealed class ExtensionDiagnosticItemViewModel
    {
        public ExtensionDiagnosticItemViewModel(ExtensionDiagnostic diagnostic)
        {
            UnderlyingDiagnostic = diagnostic ?? throw new ArgumentNullException(nameof(diagnostic));
            SeverityBadge = diagnostic.Severity switch
            {
                ExtensionDiagnosticSeverity.Error => "ERROR",
                ExtensionDiagnosticSeverity.Warning => "WARN",
                _ => "INFO"
            };
            SourceExtensionId = string.IsNullOrWhiteSpace(diagnostic.SourceExtensionId)
                ? "Host"
                : diagnostic.SourceExtensionId!;
            Detail = diagnostic.Detail ?? string.Empty;
        }

        public ExtensionDiagnostic UnderlyingDiagnostic { get; }
        public string Code => UnderlyingDiagnostic.Code;
        public ExtensionDiagnosticSeverity Severity => UnderlyingDiagnostic.Severity;
        public string SeverityBadge { get; }
        public string Message => UnderlyingDiagnostic.Message;
        public string SourceExtensionId { get; }
        public string Detail { get; }
        public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    }

    public sealed class PluginConformanceCheckItemViewModel
    {
        public PluginConformanceCheckItemViewModel(ExtensionConformanceCheckResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            CheckName = result.CheckName;
            Passed = result.Passed;
            Detail = result.Detail;
        }

        public string CheckName { get; }
        public bool Passed { get; }
        public string StatusBadge => Passed ? "PASS" : "FAIL";
        public string Detail { get; }
    }

    public sealed class PluginItemViewModel : ViewModelBase
    {
        private readonly BulkObservableCollection<ExtensionDiagnosticItemViewModel> _verificationDiagnostics = new();
        private readonly BulkObservableCollection<PluginConformanceCheckItemViewModel> _conformanceChecks = new();
        private string _lastVerificationSummary = string.Empty;
        private string _conformanceStatusBadge = "NOT RUN";
        private bool _hasConformancePassed;

        public PluginItemViewModel(PluginRuntimeEntry entry)
        {
            UnderlyingEntry = entry ?? throw new ArgumentNullException(nameof(entry));

            Id = entry.PluginId;
            Name = string.IsNullOrWhiteSpace(entry.Name) ? entry.PluginId : entry.Name;
            Version = string.IsNullOrWhiteSpace(entry.Version) ? "0.0.0" : entry.Version;
            VersionDisplay = entry.Origin == PluginOrigin.LegacyDecryptionPlugin
                ? "legacy"
                : $"v{Version}";
            Origin = entry.Origin;
            OriginLabel = entry.Origin == PluginOrigin.LegacyDecryptionPlugin
                ? "Legacy Decryption Plugin"
                : "Extension SDK Package";
            Status = entry.Status;
            StatusBadge = FormatStatusBadge(entry.Status);
            IsolationMode = entry.Manifest?.IsolationMode;
            IsOutOfProcessIsolated = entry.Manifest?.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess;
            IsolationLabel = ResolveIsolationLabel(entry);
            RiskLevel = ResolveRiskLevel(entry);
            RiskBadge = PluginPermissionRiskItemViewModel.FormatRiskBadge(RiskLevel);
            RiskSummary = ResolveRiskSummary(entry);
            PermissionRiskSummary = BuildPermissionRiskSummary(entry, RiskBadge, IsolationLabel);
            IsIntegrityVerified = entry.Origin == PluginOrigin.ExtensionPackage
                && entry.VerificationResult is { IsIntegrityValid: true };
            IntegrityStatusBadge = ResolveIntegrityStatusBadge(entry);
            VerifiedFileHashCount = (string.IsNullOrWhiteSpace(entry.Manifest?.Sha256) ? 0 : 1)
                + (entry.Manifest?.FileHashes?.Count ?? 0);
            OutOfProcessFaultSummary = BuildOutOfProcessFaultSummary(entry);

            IsEnabled = entry.IsEnabled;
            RequiresConsent = entry.Status == PluginRuntimeStatus.AwaitingConsent
                || (entry.Origin == PluginOrigin.ExtensionPackage
                    && entry.Manifest?.IsolationMode == ExtensionIsolationMode.TrustedInProcess
                    && !entry.HasInProcessConsent
                    && entry.Status != PluginRuntimeStatus.VerificationFailed
                    && entry.Status != PluginRuntimeStatus.Loaded);

            PackageRootDirectory = entry.PackageRootDirectory ?? string.Empty;
            PackageRootDirectoryDisplay = string.IsNullOrWhiteSpace(PackageRootDirectory) ? "—" : PackageRootDirectory;
            EntryAssemblyPath = !string.IsNullOrWhiteSpace(entry.EntryAssemblyPath)
                ? entry.EntryAssemblyPath!
                : (entry.Manifest?.EntryAssembly ?? string.Empty);
            EntryAssemblyPathDisplay = string.IsNullOrWhiteSpace(EntryAssemblyPath) ? "—" : EntryAssemblyPath;

            IsToggleable = entry.Origin == PluginOrigin.ExtensionPackage
                && entry.Status != PluginRuntimeStatus.VerificationFailed
                && !string.IsNullOrWhiteSpace(PackageRootDirectory);
            CanEnable = IsToggleable && !IsEnabled;
            CanDisable = entry.Origin == PluginOrigin.ExtensionPackage
                && (IsEnabled || entry.Status == PluginRuntimeStatus.Faulted);
            CanVerify = entry.Origin == PluginOrigin.ExtensionPackage
                && !string.IsNullOrWhiteSpace(PackageRootDirectory);
            CanOpenPackageFolder = !string.IsNullOrWhiteSpace(PackageRootDirectory);

            Publisher = string.IsNullOrWhiteSpace(entry.Manifest?.Publisher) ? "—" : entry.Manifest!.Publisher;
            LicenseSpdx = string.IsNullOrWhiteSpace(entry.Manifest?.LicenseSpdx) ? "—" : entry.Manifest!.LicenseSpdx;
            Sha256 = !string.IsNullOrWhiteSpace(entry.EffectiveSha256)
                ? entry.EffectiveSha256!
                : (!string.IsNullOrWhiteSpace(entry.Manifest?.Sha256) ? entry.Manifest!.Sha256 : "—");
            ApiCompatibilitySummary = BuildApiCompatibilitySummary(entry);

            Capabilities = (entry.Capabilities ?? Array.Empty<ExtensionCapabilityDescriptor>())
                .Select(static c => new PluginCapabilityItemViewModel(c))
                .ToArray();
            CapabilitiesSummary = BuildCapabilitiesSummary(entry, Capabilities);

            RegisteredProvidersSummary = BuildRegisteredProvidersSummary(entry);

            LastFaultSummary = entry.LastFault is null
                ? string.Empty
                : $"[{entry.LastFault.Code}] {entry.LastFault.Message}";
            LastFaultDetail = entry.LastFault?.Detail ?? string.Empty;

            PermissionRisks = BuildPermissionRisks(entry);

            PopulateInitialDiagnostics(entry);
        }

        public PluginRuntimeEntry UnderlyingEntry { get; }

        public string Id { get; }
        public string Name { get; }
        public string Version { get; }
        public string VersionDisplay { get; }
        public PluginOrigin Origin { get; }
        public string OriginLabel { get; }
        public PluginRuntimeStatus Status { get; }
        public string StatusBadge { get; }
        public ExtensionIsolationMode? IsolationMode { get; }
        public bool IsOutOfProcessIsolated { get; }
        public string IsolationLabel { get; }
        public ExtensionRiskLevel RiskLevel { get; }
        public string RiskBadge { get; }
        public string RiskSummary { get; }
        public string PermissionRiskSummary { get; }
        public bool IsIntegrityVerified { get; private set; }
        public string IntegrityStatusBadge { get; private set; }
        public int VerifiedFileHashCount { get; }
        public string OutOfProcessFaultSummary { get; }
        public bool RequiresConsent { get; }
        public bool IsEnabled { get; }
        public bool IsToggleable { get; }
        public bool CanEnable { get; }
        public bool CanDisable { get; }
        public bool CanVerify { get; }
        public bool CanOpenPackageFolder { get; }
        public string Publisher { get; }
        public string LicenseSpdx { get; }
        public string Sha256 { get; }
        public string ApiCompatibilitySummary { get; }
        public string PackageRootDirectory { get; }
        public string PackageRootDirectoryDisplay { get; }
        public string EntryAssemblyPath { get; }
        public string EntryAssemblyPathDisplay { get; }
        public string CapabilitiesSummary { get; }
        public string RegisteredProvidersSummary { get; }
        public string LastFaultSummary { get; }
        public string LastFaultDetail { get; }
        public bool HasLastFault => !string.IsNullOrWhiteSpace(LastFaultSummary);
        public bool HasLastFaultDetail => !string.IsNullOrWhiteSpace(LastFaultDetail);

        public IReadOnlyList<PluginCapabilityItemViewModel> Capabilities { get; }
        public bool HasCapabilities => Capabilities.Count > 0;
        public bool HasNoCapabilities => Capabilities.Count == 0;

        public IReadOnlyList<PluginPermissionRiskItemViewModel> PermissionRisks { get; }
        public bool HasPermissionRisks => PermissionRisks.Count > 0;
        public bool HasNoPermissionRisks => PermissionRisks.Count == 0;

        public ObservableCollection<ExtensionDiagnosticItemViewModel> VerificationDiagnostics => _verificationDiagnostics;
        public bool HasVerificationDiagnostics => _verificationDiagnostics.Count > 0;
        public bool HasNoVerificationDiagnostics => _verificationDiagnostics.Count == 0;

        public ObservableCollection<PluginConformanceCheckItemViewModel> ConformanceChecks => _conformanceChecks;
        public bool HasConformanceChecks => _conformanceChecks.Count > 0;

        public string LastVerificationSummary
        {
            get => _lastVerificationSummary;
            private set
            {
                if (SetProperty(ref _lastVerificationSummary, value))
                {
                    OnPropertyChanged(nameof(HasLastVerificationSummary));
                }
            }
        }

        public bool HasLastVerificationSummary => !string.IsNullOrWhiteSpace(_lastVerificationSummary);

        public string ConformanceStatusBadge
        {
            get => _conformanceStatusBadge;
            private set => SetProperty(ref _conformanceStatusBadge, value);
        }

        public bool HasConformancePassed
        {
            get => _hasConformancePassed;
            private set => SetProperty(ref _hasConformancePassed, value);
        }

        public void ApplyVerificationReport(PluginPackageVerificationReport report)
        {
            ArgumentNullException.ThrowIfNull(report);

            if (report.VerificationResult is not null)
            {
                IsIntegrityVerified = report.VerificationResult.IsIntegrityValid;
                IntegrityStatusBadge = report.VerificationResult.IsIntegrityValid ? "SHA-256 VERIFIED" : "INTEGRITY FAILED";
                OnPropertyChanged(nameof(IsIntegrityVerified));
                OnPropertyChanged(nameof(IntegrityStatusBadge));
            }

            var diagnostics = new List<ExtensionDiagnosticItemViewModel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (report.Diagnostics is not null)
            {
                for (int i = 0; i < report.Diagnostics.Count; i++)
                {
                    ExtensionDiagnostic diag = report.Diagnostics[i];
                    string key = $"{diag.Code}|{diag.Severity}|{diag.SourceExtensionId}|{diag.Message}";
                    if (seen.Add(key))
                    {
                        diagnostics.Add(new ExtensionDiagnosticItemViewModel(diag));
                    }
                }
            }

            if (UnderlyingEntry.LastFault is not null)
            {
                ExtensionDiagnostic fault = UnderlyingEntry.LastFault;
                string key = $"{fault.Code}|{fault.Severity}|{fault.SourceExtensionId}|{fault.Message}";
                if (seen.Add(key))
                {
                    diagnostics.Add(new ExtensionDiagnosticItemViewModel(fault));
                }
            }

            _verificationDiagnostics.ReplaceAll(diagnostics);

            if (report.ConformanceReport is not null)
            {
                var checks = new PluginConformanceCheckItemViewModel[report.ConformanceReport.Checks.Count];
                for (int i = 0; i < report.ConformanceReport.Checks.Count; i++)
                {
                    checks[i] = new PluginConformanceCheckItemViewModel(report.ConformanceReport.Checks[i]);
                }

                _conformanceChecks.ReplaceAll(checks);
            }
            else
            {
                _conformanceChecks.ReplaceAll(Array.Empty<PluginConformanceCheckItemViewModel>());
            }

            if (report.IsValid && report.ConformanceReport is not null)
            {
                HasConformancePassed = report.ConformanceReport.AllPassed;
                ConformanceStatusBadge = report.ConformanceReport.AllPassed
                    ? string.Create(CultureInfo.InvariantCulture, $"PASSED ({report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count})")
                    : string.Create(CultureInfo.InvariantCulture, $"FAILED ({report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count})");
                LastVerificationSummary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Verified — manifest & SHA-256 valid; conformance {report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count} passed.");
            }
            else if (report.IsValid)
            {
                HasConformancePassed = false;
                ConformanceStatusBadge = "NOT RUN";
                LastVerificationSummary = RequiresConsent
                    ? "Manifest, API compatibility, and SHA-256 integrity passed. Grant in-process trust consent to run live conformance checks."
                    : "Manifest, API compatibility, and SHA-256 integrity passed.";
            }
            else if (report.ConformanceReport is not null && !report.ConformanceReport.AllPassed)
            {
                HasConformancePassed = false;
                ConformanceStatusBadge = string.Create(
                    CultureInfo.InvariantCulture,
                    $"FAILED ({report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count})");
                LastVerificationSummary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Conformance failed ({report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count} passed, {report.ConformanceReport.FailedCount} failed).");
            }
            else
            {
                HasConformancePassed = false;
                ConformanceStatusBadge = "VERIFY FAILED";
                LastVerificationSummary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Verification failed with {VerificationDiagnostics.Count} diagnostic(s).");
            }

            OnPropertyChanged(nameof(HasVerificationDiagnostics));
            OnPropertyChanged(nameof(HasNoVerificationDiagnostics));
            OnPropertyChanged(nameof(HasConformanceChecks));
        }

        public bool MatchesSearch(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return true;
            }

            return Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || Publisher.Contains(query, StringComparison.OrdinalIgnoreCase)
                || LicenseSpdx.Contains(query, StringComparison.OrdinalIgnoreCase)
                || StatusBadge.Contains(query, StringComparison.OrdinalIgnoreCase)
                || IsolationLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
                || CapabilitiesSummary.Contains(query, StringComparison.OrdinalIgnoreCase)
                || RegisteredProvidersSummary.Contains(query, StringComparison.OrdinalIgnoreCase)
                || PackageRootDirectory.Contains(query, StringComparison.OrdinalIgnoreCase)
                || EntryAssemblyPath.Contains(query, StringComparison.OrdinalIgnoreCase)
                || LastFaultSummary.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        private void PopulateInitialDiagnostics(PluginRuntimeEntry entry)
        {
            var diagnostics = new List<ExtensionDiagnosticItemViewModel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (entry.VerificationResult?.Diagnostics is not null)
            {
                for (int i = 0; i < entry.VerificationResult.Diagnostics.Count; i++)
                {
                    ExtensionDiagnostic diag = entry.VerificationResult.Diagnostics[i];
                    string key = $"{diag.Code}|{diag.Severity}|{diag.SourceExtensionId}|{diag.Message}";
                    if (seen.Add(key))
                    {
                        diagnostics.Add(new ExtensionDiagnosticItemViewModel(diag));
                    }
                }
            }

            if (entry.LastFault is not null)
            {
                ExtensionDiagnostic fault = entry.LastFault;
                string key = $"{fault.Code}|{fault.Severity}|{fault.SourceExtensionId}|{fault.Message}";
                if (seen.Add(key))
                {
                    diagnostics.Add(new ExtensionDiagnosticItemViewModel(fault));
                }
            }

            _verificationDiagnostics.ReplaceAll(diagnostics);
        }

        private static IReadOnlyList<PluginPermissionRiskItemViewModel> BuildPermissionRisks(PluginRuntimeEntry entry)
        {
            if (entry.RiskReport?.Items is { Count: > 0 })
            {
                return entry.RiskReport.Items
                    .Select(static item => new PluginPermissionRiskItemViewModel(item))
                    .ToArray();
            }

            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return new[]
                {
                    new PluginPermissionRiskItemViewModel(new ExtensionPermissionRiskItem(
                        "LegacyDecryptionAssembly",
                        ExtensionRiskLevel.Medium,
                        "Loaded in-process from the legacy decryption plugins directory without an extension.json manifest."))
                };
            }

            return Array.Empty<PluginPermissionRiskItemViewModel>();
        }

        private static string FormatStatusBadge(PluginRuntimeStatus status) => status switch
        {
            PluginRuntimeStatus.Loaded => "LOADED",
            PluginRuntimeStatus.Disabled => "DISABLED",
            PluginRuntimeStatus.AwaitingConsent => "AWAITING CONSENT",
            PluginRuntimeStatus.OutOfProcessReady => "OUT-OF-PROCESS",
            PluginRuntimeStatus.VerificationFailed => "VERIFY FAILED",
            PluginRuntimeStatus.Faulted => "FAULTED",
            PluginRuntimeStatus.LegacyDecryptionLoaded => "LEGACY",
            _ => status.ToString().ToUpperInvariant()
        };

        private static string ResolveIsolationLabel(PluginRuntimeEntry entry)
        {
            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return "Decryption";
            }

            if (entry.Manifest?.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess)
            {
                return "Out-of-Process";
            }

            return "In-Process";
        }

        private static ExtensionRiskLevel ResolveRiskLevel(PluginRuntimeEntry entry)
        {
            if (entry.RiskReport is not null)
            {
                return entry.RiskReport.OverallRiskLevel;
            }

            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return ExtensionRiskLevel.Medium;
            }

            if (entry.Status == PluginRuntimeStatus.VerificationFailed)
            {
                return ExtensionRiskLevel.High;
            }

            return ExtensionRiskLevel.Low;
        }

        private static string ResolveRiskSummary(PluginRuntimeEntry entry)
        {
            if (!string.IsNullOrWhiteSpace(entry.RiskReport?.Summary))
            {
                return entry.RiskReport!.Summary;
            }

            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return "Legacy stream-transform assembly loaded in-process from the decryption plugins directory.";
            }

            if (entry.Status == PluginRuntimeStatus.VerificationFailed)
            {
                return "Package failed pre-load manifest or SHA-256 integrity verification.";
            }

            return "No elevated permissions declared.";
        }

        private static string BuildApiCompatibilitySummary(PluginRuntimeEntry entry)
        {
            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return "Legacy IStreamTransformProvider / IGameVariantAdapter";
            }

            if (entry.Manifest is null)
            {
                return "Manifest unreadable";
            }

            string range = string.IsNullOrWhiteSpace(entry.Manifest.MaxApiVersion)
                ? $">={entry.Manifest.MinApiVersion}"
                : $"{entry.Manifest.MinApiVersion} .. {entry.Manifest.MaxApiVersion}";

            if (entry.VerificationResult is null)
            {
                return range;
            }

            string compat = entry.VerificationResult.IsApiCompatible ? "Compatible" : "Incompatible";
            string integrity = entry.VerificationResult.IsIntegrityValid ? "SHA-256 OK" : "Integrity Failed";
            return $"{range} ({compat}, {integrity})";
        }

        private static string BuildCapabilitiesSummary(
            PluginRuntimeEntry entry,
            IReadOnlyList<PluginCapabilityItemViewModel> capabilities)
        {
            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return "Decryption / Stream Transform Provider";
            }

            if (capabilities.Count == 0)
            {
                return "None declared";
            }

            return string.Join(", ", capabilities.Select(static c => c.Kind).Distinct(StringComparer.Ordinal));
        }

        private static string BuildRegisteredProvidersSummary(PluginRuntimeEntry entry)
        {
            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return "Managed via Plugins/Decryption directory";
            }

            var parts = new List<string>(3);
            if (entry.RegisteredProviderIds.Count > 0)
            {
                parts.Add($"Decryption: {string.Join(", ", entry.RegisteredProviderIds)}");
            }

            if (entry.RegisteredVariantAdapterIds.Count > 0)
            {
                parts.Add($"Variant Adapters: {string.Join(", ", entry.RegisteredVariantAdapterIds)}");
            }

            if (entry.RegisteredMiddlewareModuleIds.Count > 0)
            {
                parts.Add($"Middleware: {string.Join(", ", entry.RegisteredMiddlewareModuleIds)}");
            }

            if (entry.RegisteredCodecIds.Count > 0)
            {
                parts.Add($"Codecs: {string.Join(", ", entry.RegisteredCodecIds)}");
            }

            return parts.Count == 0 ? "None active" : string.Join(" | ", parts);
        }

        private static string ResolveIntegrityStatusBadge(PluginRuntimeEntry entry)
        {
            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return "LEGACY";
            }

            if (entry.VerificationResult is null)
            {
                return "UNVERIFIED";
            }

            return entry.VerificationResult.IsIntegrityValid ? "SHA-256 VERIFIED" : "INTEGRITY FAILED";
        }

        private static string BuildPermissionRiskSummary(
            PluginRuntimeEntry entry,
            string riskBadge,
            string isolationLabel)
        {
            if (entry.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return $"{riskBadge} — Legacy in-process decryption assembly";
            }

            IReadOnlyList<string>? perms = entry.Manifest?.RequiredPermissions;
            string permText = perms is { Count: > 0 } ? string.Join(", ", perms) : "None";
            return $"{riskBadge} — {permText} ({isolationLabel})";
        }

        private static string BuildOutOfProcessFaultSummary(PluginRuntimeEntry entry)
        {
            if (entry.Manifest?.IsolationMode != ExtensionIsolationMode.IsolatedOutOfProcess)
            {
                return string.Empty;
            }

            if (entry.OutOfProcessFaultCount == 0 && entry.OutOfProcessTimeoutCount == 0 && entry.OutOfProcessRecoveryCount == 0)
            {
                return "Healthy (0 faults, 0 timeouts)";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Faults: {entry.OutOfProcessFaultCount}, Timeouts: {entry.OutOfProcessTimeoutCount}, Recoveries: {entry.OutOfProcessRecoveryCount}");
        }
    }

    public sealed class PluginManagerViewModel : ViewModelBase, IDisposable
    {
        public const string FilterAll = "All";
        public const string FilterLoaded = "Loaded";
        public const string FilterDisabled = "Disabled";
        public const string FilterAwaitingConsent = "Awaiting Consent";
        public const string FilterOutOfProcess = "Out-of-Process";
        public const string FilterVerificationFailed = "Verification Failed";
        public const string FilterFaulted = "Faulted";
        public const string FilterLegacyDecryption = "Legacy Decryption";

        private static readonly string[] StatusFilterChoices =
        {
            FilterAll,
            FilterLoaded,
            FilterDisabled,
            FilterAwaitingConsent,
            FilterOutOfProcess,
            FilterVerificationFailed,
            FilterFaulted,
            FilterLegacyDecryption
        };

        private readonly PluginRuntimeManager _runtimeManager;
        private readonly bool _requireIntegrityCheck;
        private readonly bool _ownsRuntimeManager;
        private readonly List<PluginItemViewModel> _allPlugins = new();
        private readonly BulkObservableCollection<PluginItemViewModel> _filteredPlugins = new();
        private readonly BulkObservableCollection<string> _pluginDirectories = new();
        private readonly BulkObservableCollection<ExtensionDiagnosticItemViewModel> _hostDiagnostics = new();
        private readonly BulkObservableCollection<ExtensionDiagnosticItemViewModel> _conflictResolutions = new();
        private readonly HashSet<string> _configuredAdditionalDirectories = new(SafePathValidator.PathComparer);

        private readonly RelayCommand _reloadPluginsCommand;
        private readonly RelayCommand _enableSelectedPluginCommand;
        private readonly RelayCommand _disableSelectedPluginCommand;
        private readonly RelayCommand _confirmTrustInProcessConsentCommand;
        private readonly RelayCommand _cancelTrustInProcessConsentCommand;
        private readonly AsyncRelayCommand _addPluginDirectoryCommand;
        private readonly RelayCommand _removeSelectedPluginDirectoryCommand;
        private readonly AsyncRelayCommand _verifySelectedPluginCommand;
        private readonly AsyncRelayCommand _runSelectedPluginConformanceCommand;
        private readonly RelayCommand _openPluginsDirectoryCommand;
        private readonly RelayCommand _openSelectedPackageDirectoryCommand;
        private readonly RelayCommand _closeCommand;

        private string _searchText = string.Empty;
        private int _selectedStatusFilterIndex;
        private bool _isBusy;
        private string _statusText = "Ready.";
        private string _summaryBadgeText = "0 plugin(s)";
        private PluginItemViewModel? _selectedPlugin;
        private PluginItemViewModel? _pendingConsentPlugin;
        private string? _selectedPluginDirectory;
        private PluginPackageVerificationReport? _lastVerificationReport;
        private bool _hasDecryptionPluginsChanged;
        private bool _disposed;

        public PluginManagerViewModel(
            PluginRuntimeManager runtimeManager,
            bool initializeOnConstruct = true,
            bool requireIntegrityCheck = true,
            bool ownsRuntimeManager = false)
        {
            _runtimeManager = runtimeManager ?? throw new ArgumentNullException(nameof(runtimeManager));
            _requireIntegrityCheck = requireIntegrityCheck;
            _ownsRuntimeManager = ownsRuntimeManager;

            _reloadPluginsCommand = new RelayCommand(
                () => AsyncTaskObserver.Observe(ReloadPluginsAsync(), "PluginManagerViewModel.ReloadPlugins"),
                () => !IsBusy && !_disposed);
            _enableSelectedPluginCommand = new RelayCommand(
                () => EnableSelectedPlugin(confirmedInProcessConsent: false),
                () => !IsBusy && !_disposed && SelectedPlugin is { CanEnable: true });
            _disableSelectedPluginCommand = new RelayCommand(
                () => DisableSelectedPlugin(),
                () => !IsBusy && !_disposed && SelectedPlugin is { CanDisable: true });
            _confirmTrustInProcessConsentCommand = new RelayCommand(
                () => ConfirmTrustInProcessConsent(),
                CanConfirmTrustInProcessConsent);
            _cancelTrustInProcessConsentCommand = new RelayCommand(
                CancelTrustInProcessConsent,
                () => !IsBusy && HasPendingConsent);
            _addPluginDirectoryCommand = new AsyncRelayCommand(
                PickAndAddPluginDirectoryAsync,
                () => !IsBusy && !_disposed);
            _removeSelectedPluginDirectoryCommand = new RelayCommand(
                () => AsyncTaskObserver.Observe(RemoveSelectedPluginDirectoryAsync(), "PluginManagerViewModel.RemoveSelectedPluginDirectory"),
                () => !IsBusy && !_disposed && CanRemoveSelectedPluginDirectory);
            _verifySelectedPluginCommand = new AsyncRelayCommand(
                ct => VerifySelectedPluginAsync(ct),
                () => !IsBusy && !_disposed && SelectedPlugin is { CanVerify: true });
            _runSelectedPluginConformanceCommand = new AsyncRelayCommand(
                ct => RunSelectedPluginConformanceAsync(ct),
                () => !IsBusy && !_disposed && SelectedPlugin is { CanVerify: true });
            _openPluginsDirectoryCommand = new RelayCommand(OpenUserPluginsFolder, () => !IsBusy);
            _openSelectedPackageDirectoryCommand = new RelayCommand(
                OpenSelectedPackageFolder,
                () => !IsBusy && SelectedPlugin is { CanOpenPackageFolder: true });
            _closeCommand = new RelayCommand(() => RequestClose?.Invoke());

            if (initializeOnConstruct)
            {
                try
                {
                    if (_runtimeManager.GetEntries().Count == 0)
                    {
                        _runtimeManager.DiscoverAndLoadAll(_requireIntegrityCheck);
                    }
                }
                catch (Exception ex)
                {
                    _statusText = $"Plugin discovery reported an error: {ex.Message}";
                }
            }

            RefreshFromManager();
        }

        public event Action? RequestClose;

        public Func<string, string?, Task<string?>>? PickFolderAsync { get; set; }
        public Action<string>? OpenFolderInShell { get; set; }
        public Action<Action>? DispatchToUi { get; set; }

        public string DialogTitle => "Plugin & Extension Manager";

        public PluginRuntimeManager RuntimeManager => _runtimeManager;

        public IReadOnlyList<string> StatusFilterOptions => StatusFilterChoices;

        public ObservableCollection<PluginItemViewModel> FilteredPlugins => _filteredPlugins;

        public ObservableCollection<string> PluginDirectories => _pluginDirectories;

        public ObservableCollection<ExtensionDiagnosticItemViewModel> HostDiagnostics => _hostDiagnostics;

        public ObservableCollection<ExtensionDiagnosticItemViewModel> ConflictResolutions => _conflictResolutions;

        public string OpenPluginsDirectoryPath => PluginRuntimeManager.GetUserPluginsDirectory();

        public bool HasDecryptionPluginsChanged
        {
            get => _hasDecryptionPluginsChanged;
            private set => SetProperty(ref _hasDecryptionPluginsChanged, value);
        }

        public PluginPackageVerificationReport? LastVerificationReport
        {
            get => _lastVerificationReport;
            private set => SetProperty(ref _lastVerificationReport, value);
        }

        public string SearchText
        {
            get => _searchText;
            set
            {
                string normalized = value ?? string.Empty;
                if (SetProperty(ref _searchText, normalized))
                {
                    ApplyFilter(SelectedPlugin?.Id);
                }
            }
        }

        public int SelectedStatusFilterIndex
        {
            get => _selectedStatusFilterIndex;
            set
            {
                int clamped = Math.Clamp(value, 0, StatusFilterChoices.Length - 1);
                if (SetProperty(ref _selectedStatusFilterIndex, clamped))
                {
                    OnPropertyChanged(nameof(SelectedStatusFilter));
                    ApplyFilter(SelectedPlugin?.Id);
                }
            }
        }

        public string SelectedStatusFilter
        {
            get => StatusFilterChoices[_selectedStatusFilterIndex];
            set
            {
                int index = Array.FindIndex(
                    StatusFilterChoices,
                    option => string.Equals(option, value, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    SelectedStatusFilterIndex = index;
                }
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    NotifyAllCommands();
                }
            }
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public string SummaryBadgeText
        {
            get => _summaryBadgeText;
            private set => SetProperty(ref _summaryBadgeText, value);
        }

        public PluginItemViewModel? SelectedPlugin
        {
            get => _selectedPlugin;
            set
            {
                if (SetProperty(ref _selectedPlugin, value))
                {
                    OnPropertyChanged(nameof(HasSelectedPlugin));
                    OnPropertyChanged(nameof(HasNoSelectedPlugin));
                    OnPropertyChanged(nameof(SelectedPluginIsolationModeSummary));
                    OnPropertyChanged(nameof(SelectedPluginIntegrityStatusSummary));
                    OnPropertyChanged(nameof(SelectedPluginPermissionRiskSummary));
                    OnPropertyChanged(nameof(SelectedPluginConformanceStatusSummary));
                    SyncPendingConsentForSelection(value);
                    OnPropertyChanged(nameof(ShowSelectedPluginConsentBanner));
                    NotifyAllCommands();
                }
            }
        }

        public bool HasSelectedPlugin => _selectedPlugin is not null;

        public bool HasNoSelectedPlugin => _selectedPlugin is null;

        public string SelectedPluginIsolationModeSummary =>
            _selectedPlugin?.IsolationLabel ?? "—";

        public string SelectedPluginIntegrityStatusSummary =>
            _selectedPlugin?.IntegrityStatusBadge ?? "—";

        public string SelectedPluginPermissionRiskSummary =>
            _selectedPlugin?.PermissionRiskSummary ?? "—";

        public string SelectedPluginConformanceStatusSummary =>
            _selectedPlugin?.ConformanceStatusBadge ?? "—";

        public bool HasNoPlugins => FilteredPlugins.Count == 0;

        public PluginItemViewModel? PendingConsentPlugin
        {
            get => _pendingConsentPlugin;
            private set
            {
                if (SetProperty(ref _pendingConsentPlugin, value))
                {
                    OnPropertyChanged(nameof(HasPendingConsent));
                    OnPropertyChanged(nameof(ShowSelectedPluginConsentBanner));
                    NotifyAllCommands();
                }
            }
        }

        public bool HasPendingConsent => _pendingConsentPlugin is not null;

        public bool ShowSelectedPluginConsentBanner =>
            _pendingConsentPlugin is not null
            && _selectedPlugin is not null
            && string.Equals(_pendingConsentPlugin.Id, _selectedPlugin.Id, StringComparison.OrdinalIgnoreCase);

        public string? SelectedPluginDirectory
        {
            get => _selectedPluginDirectory;
            set
            {
                if (SetProperty(ref _selectedPluginDirectory, value))
                {
                    OnPropertyChanged(nameof(CanRemoveSelectedPluginDirectory));
                    _removeSelectedPluginDirectoryCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool CanRemoveSelectedPluginDirectory =>
            !string.IsNullOrWhiteSpace(_selectedPluginDirectory)
            && IsConfiguredAdditionalDirectory(_selectedPluginDirectory);

        public bool HasPluginDirectories => PluginDirectories.Count > 0;
        public bool HasNoPluginDirectories => PluginDirectories.Count == 0;

        public bool HasHostDiagnostics => HostDiagnostics.Count > 0;
        public bool HasNoHostDiagnostics => HostDiagnostics.Count == 0;

        public bool HasConflictResolutions => ConflictResolutions.Count > 0;
        public bool HasNoConflictResolutions => ConflictResolutions.Count == 0;

        public RelayCommand ReloadPluginsCommand => _reloadPluginsCommand;
        public RelayCommand EnableSelectedPluginCommand => _enableSelectedPluginCommand;
        public RelayCommand DisableSelectedPluginCommand => _disableSelectedPluginCommand;
        public RelayCommand ConfirmTrustInProcessConsentCommand => _confirmTrustInProcessConsentCommand;
        public RelayCommand CancelTrustInProcessConsentCommand => _cancelTrustInProcessConsentCommand;
        public AsyncRelayCommand AddPluginDirectoryCommand => _addPluginDirectoryCommand;
        public RelayCommand RemoveSelectedPluginDirectoryCommand => _removeSelectedPluginDirectoryCommand;
        public AsyncRelayCommand VerifySelectedPluginCommand => _verifySelectedPluginCommand;
        public AsyncRelayCommand RunSelectedPluginConformanceCommand => _runSelectedPluginConformanceCommand;
        public RelayCommand OpenPluginsDirectoryCommand => _openPluginsDirectoryCommand;
        public RelayCommand OpenSelectedPackageDirectoryCommand => _openSelectedPackageDirectoryCommand;
        public RelayCommand CloseCommand => _closeCommand;

        public void RefreshFromManager(string? preferredSelectedPluginId = null)
        {
            if (_disposed)
            {
                return;
            }

            string? targetId = preferredSelectedPluginId ?? SelectedPlugin?.Id;

            _allPlugins.Clear();
            IReadOnlyList<PluginRuntimeEntry> entries = _runtimeManager.GetEntries();
            for (int i = 0; i < entries.Count; i++)
            {
                _allPlugins.Add(new PluginItemViewModel(entries[i]));
            }

            RefreshDirectories();
            ApplyFilter(targetId);
            RefreshConflictResolutionsAndDiagnostics(extraDiagnostics: null);
            UpdateSummaryBadge();
            NotifyAllCommands();
        }

        public void ReloadPlugins()
        {
            if (_disposed)
            {
                return;
            }

            string? previousSelectedId = SelectedPlugin?.Id;
            HashSet<string> providersBefore = CaptureActiveDecryptionSignature();

            try
            {
                IsBusy = true;
                _runtimeManager.ReloadAll(_requireIntegrityCheck);
                PendingConsentPlugin = null;
                RefreshFromManager(previousSelectedId);

                if (DecryptionSignatureChanged(providersBefore)
                    || _allPlugins.Any(static p => p.Origin == PluginOrigin.LegacyDecryptionPlugin
                        || p.UnderlyingEntry.RegisteredProviderIds.Count > 0
                        || p.UnderlyingEntry.RegisteredVariantAdapterIds.Count > 0))
                {
                    HasDecryptionPluginsChanged = true;
                }

                StatusText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Reloaded plugins: {_allPlugins.Count} discovered ({CountActivePlugins()} active).");
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to reload plugins: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task ReloadPluginsAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed || IsBusy)
            {
                return;
            }

            string? previousSelectedId = SelectedPlugin?.Id;
            HashSet<string> providersBefore = CaptureActiveDecryptionSignature();

            RunOnUi(() =>
            {
                IsBusy = true;
                StatusText = "Reloading plugins...";
            });

            try
            {
                await Task.Run(() => _runtimeManager.ReloadAll(_requireIntegrityCheck), cancellationToken).ConfigureAwait(false);
                if (_disposed)
                {
                    return;
                }

                RunOnUi(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    PendingConsentPlugin = null;
                    RefreshFromManager(previousSelectedId);

                    if (DecryptionSignatureChanged(providersBefore)
                        || _allPlugins.Any(static p => p.Origin == PluginOrigin.LegacyDecryptionPlugin
                            || p.UnderlyingEntry.RegisteredProviderIds.Count > 0
                            || p.UnderlyingEntry.RegisteredVariantAdapterIds.Count > 0))
                    {
                        HasDecryptionPluginsChanged = true;
                    }

                    StatusText = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Reloaded plugins: {_allPlugins.Count} discovered ({CountActivePlugins()} active).");
                });
            }
            catch (OperationCanceledException)
            {
                RunOnUi(() => StatusText = "Plugin reload cancelled.");
            }
            catch (Exception ex)
            {
                RunOnUi(() => StatusText = $"Failed to reload plugins: {ex.Message}");
            }
            finally
            {
                RunOnUi(() => IsBusy = false);
            }
        }

        public PluginOperationResult? EnableSelectedPlugin(bool confirmedInProcessConsent)
        {
            if (_disposed || SelectedPlugin is null)
            {
                return null;
            }

            PluginItemViewModel target = SelectedPlugin;
            if (target.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                StatusText = $"Legacy decryption plugin '{target.Name}' is managed via the decryption plugins folder.";
                return null;
            }

            if (target.Status == PluginRuntimeStatus.VerificationFailed)
            {
                StatusText = $"Cannot enable '{target.Name}': package verification failed.";
                return null;
            }

            if (!confirmedInProcessConsent && target.RequiresConsent)
            {
                HashSet<string> providersBeforeConsentCheck = CaptureActiveDecryptionSignature();
                PluginOperationResult consentResult = _runtimeManager.EnablePlugin(
                    target.Id,
                    grantInProcessConsent: false,
                    requireIntegrityCheck: _requireIntegrityCheck);

                RefreshFromManager(target.Id);
                if (DecryptionSignatureChanged(providersBeforeConsentCheck))
                {
                    HasDecryptionPluginsChanged = true;
                }

                PluginItemViewModel? refreshed = FindPluginById(target.Id);
                if (refreshed is not null && refreshed.Status == PluginRuntimeStatus.AwaitingConsent)
                {
                    PendingConsentPlugin = refreshed;
                    StatusText = $"Explicit in-process trust consent is required before enabling '{refreshed.Name}'. Review the permission risks and click Trust & Enable.";
                }
                else
                {
                    PendingConsentPlugin = null;
                    StatusText = consentResult.Message;
                }

                return consentResult;
            }

            return EnablePluginCore(target.Id, grantInProcessConsent: confirmedInProcessConsent);
        }

        public PluginOperationResult? ConfirmTrustInProcessConsent()
        {
            if (_disposed)
            {
                return null;
            }

            PluginItemViewModel? target = PendingConsentPlugin
                ?? (SelectedPlugin is { RequiresConsent: true } ? SelectedPlugin : null);
            if (target is null)
            {
                return null;
            }

            return EnablePluginCore(target.Id, grantInProcessConsent: true);
        }

        public void CancelTrustInProcessConsent()
        {
            if (PendingConsentPlugin is null)
            {
                return;
            }

            string pluginName = PendingConsentPlugin.Name;
            PendingConsentPlugin = null;
            StatusText = $"Cancelled in-process trust consent for '{pluginName}'. Plugin was not loaded.";
        }

        public PluginOperationResult? DisableSelectedPlugin()
        {
            if (_disposed || SelectedPlugin is null)
            {
                return null;
            }

            PluginItemViewModel target = SelectedPlugin;
            HashSet<string> providersBefore = CaptureActiveDecryptionSignature();
            bool hadDecryptionContribution = target.UnderlyingEntry.RegisteredProviderIds.Count > 0
                || target.UnderlyingEntry.RegisteredVariantAdapterIds.Count > 0;

            try
            {
                PluginOperationResult result = _runtimeManager.DisablePlugin(target.Id);
                PendingConsentPlugin = null;
                RefreshFromManager(target.Id);

                if (hadDecryptionContribution || DecryptionSignatureChanged(providersBefore))
                {
                    HasDecryptionPluginsChanged = true;
                }

                StatusText = result.Message;
                return result;
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to disable plugin '{target.Name}': {ex.Message}";
                return null;
            }
        }

        public bool AddPluginDirectory(string path)
        {
            if (_disposed || string.IsNullOrWhiteSpace(path))
            {
                StatusText = "Enter or select a valid plugin folder path.";
                return false;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(path.Trim());
            }
            catch (Exception ex)
            {
                StatusText = $"Invalid plugin folder path: {ex.Message}";
                return false;
            }

            try
            {
                bool added = _runtimeManager.AddPluginDirectory(normalized);
                if (!added)
                {
                    StatusText = $"Plugin folder '{normalized}' is already configured.";
                    RefreshDirectories();
                    SelectedPluginDirectory = normalized;
                    return false;
                }

                HashSet<string> providersBefore = CaptureActiveDecryptionSignature();
                _runtimeManager.ReloadAll(_requireIntegrityCheck);
                RefreshFromManager(SelectedPlugin?.Id);
                SelectedPluginDirectory = normalized;

                if (DecryptionSignatureChanged(providersBefore))
                {
                    HasDecryptionPluginsChanged = true;
                }

                StatusText = $"Added plugin folder '{normalized}' ({_allPlugins.Count} plugin(s) discovered).";
                return true;
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to add plugin folder: {ex.Message}";
                return false;
            }
        }

        public bool RemoveSelectedPluginDirectory()
        {
            if (_disposed || string.IsNullOrWhiteSpace(SelectedPluginDirectory))
            {
                return false;
            }

            string targetDir = SelectedPluginDirectory;
            try
            {
                bool removed = _runtimeManager.RemovePluginDirectory(targetDir);
                if (!removed)
                {
                    StatusText = $"Built-in or session plugin folder '{targetDir}' cannot be removed.";
                    return false;
                }

                HashSet<string> providersBefore = CaptureActiveDecryptionSignature();
                _runtimeManager.ReloadAll(_requireIntegrityCheck);
                RefreshFromManager(SelectedPlugin?.Id);

                if (DecryptionSignatureChanged(providersBefore))
                {
                    HasDecryptionPluginsChanged = true;
                }

                StatusText = $"Removed plugin folder '{targetDir}'.";
                return true;
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to remove plugin folder: {ex.Message}";
                return false;
            }
        }

        public async Task<bool> AddPluginDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            if (_disposed || IsBusy)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                RunOnUi(() => StatusText = "Enter or select a valid plugin folder path.");
                return false;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(path.Trim());
            }
            catch (Exception ex)
            {
                RunOnUi(() => StatusText = $"Invalid plugin folder path: {ex.Message}");
                return false;
            }

            RunOnUi(() =>
            {
                IsBusy = true;
                StatusText = $"Adding plugin folder '{normalized}'...";
            });

            try
            {
                HashSet<string> providersBefore = CaptureActiveDecryptionSignature();
                bool added = await Task.Run(() =>
                {
                    if (!_runtimeManager.AddPluginDirectory(normalized))
                    {
                        return false;
                    }

                    _runtimeManager.ReloadAll(_requireIntegrityCheck);
                    return true;
                }, cancellationToken).ConfigureAwait(false);

                if (_disposed)
                {
                    return added;
                }

                RunOnUi(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (!added)
                    {
                        StatusText = $"Plugin folder '{normalized}' is already configured.";
                        RefreshDirectories();
                        SelectedPluginDirectory = normalized;
                        return;
                    }

                    RefreshFromManager(SelectedPlugin?.Id);
                    SelectedPluginDirectory = normalized;

                    if (DecryptionSignatureChanged(providersBefore))
                    {
                        HasDecryptionPluginsChanged = true;
                    }

                    StatusText = $"Added plugin folder '{normalized}' ({_allPlugins.Count} plugin(s) discovered).";
                });

                return added;
            }
            catch (OperationCanceledException)
            {
                RunOnUi(() => StatusText = "Adding plugin folder cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                RunOnUi(() => StatusText = $"Failed to add plugin folder: {ex.Message}");
                return false;
            }
            finally
            {
                RunOnUi(() => IsBusy = false);
            }
        }

        public async Task<bool> RemoveSelectedPluginDirectoryAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed || IsBusy || string.IsNullOrWhiteSpace(SelectedPluginDirectory))
            {
                return false;
            }

            string targetDir = SelectedPluginDirectory;
            RunOnUi(() =>
            {
                IsBusy = true;
                StatusText = $"Removing plugin folder '{targetDir}'...";
            });

            try
            {
                HashSet<string> providersBefore = CaptureActiveDecryptionSignature();
                bool removed = await Task.Run(() =>
                {
                    if (!_runtimeManager.RemovePluginDirectory(targetDir))
                    {
                        return false;
                    }

                    _runtimeManager.ReloadAll(_requireIntegrityCheck);
                    return true;
                }, cancellationToken).ConfigureAwait(false);

                if (_disposed)
                {
                    return removed;
                }

                RunOnUi(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (!removed)
                    {
                        StatusText = $"Built-in or session plugin folder '{targetDir}' cannot be removed.";
                        return;
                    }

                    RefreshFromManager(SelectedPlugin?.Id);

                    if (DecryptionSignatureChanged(providersBefore))
                    {
                        HasDecryptionPluginsChanged = true;
                    }

                    StatusText = $"Removed plugin folder '{targetDir}'.";
                });

                return removed;
            }
            catch (OperationCanceledException)
            {
                RunOnUi(() => StatusText = "Removing plugin folder cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                RunOnUi(() => StatusText = $"Failed to remove plugin folder: {ex.Message}");
                return false;
            }
            finally
            {
                RunOnUi(() => IsBusy = false);
            }
        }

        public Task<PluginPackageVerificationReport?> VerifySelectedPluginAsync(CancellationToken cancellationToken = default)
            => VerifySelectedPluginAsync(runConformanceCheck: null, cancellationToken);

        public async Task<PluginPackageVerificationReport?> VerifySelectedPluginAsync(
            bool? runConformanceCheck,
            CancellationToken cancellationToken = default)
        {
            if (_disposed || SelectedPlugin is null)
            {
                return null;
            }

            PluginItemViewModel target = SelectedPlugin;
            if (target.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                StatusText = $"Legacy decryption plugin '{target.Name}' does not have an SDK extension.json manifest to verify.";
                return null;
            }

            if (string.IsNullOrWhiteSpace(target.PackageRootDirectory))
            {
                StatusText = $"Plugin '{target.Name}' has no package directory on disk.";
                return null;
            }

            bool effectiveRunConformance = runConformanceCheck
                ?? (target.UnderlyingEntry.HasInProcessConsent || target.Status == PluginRuntimeStatus.Loaded);

            string packageDir = target.PackageRootDirectory;
            string pluginName = target.Name;
            string pluginId = target.Id;

            try
            {
                RunOnUi(() =>
                {
                    IsBusy = true;
                    StatusText = effectiveRunConformance
                        ? $"Verifying package and running conformance checks for '{pluginName}'..."
                        : $"Verifying manifest and SHA-256 integrity for '{pluginName}'...";
                });

                PluginPackageVerificationReport report = await Task.Run(
                    () => _runtimeManager.VerifyPackageAsync(
                        packageDir,
                        _requireIntegrityCheck,
                        effectiveRunConformance,
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                RunOnUi(() =>
                {
                    LastVerificationReport = report;
                    PluginItemViewModel? currentTarget = FindPluginById(pluginId) ?? target;
                    currentTarget.ApplyVerificationReport(report);
                    OnPropertyChanged(nameof(SelectedPluginIntegrityStatusSummary));
                    OnPropertyChanged(nameof(SelectedPluginConformanceStatusSummary));

                    var extraDiagnostics = new List<ExtensionDiagnostic>(report.Diagnostics);
                    if (report.ConformanceReport is not null)
                    {
                        for (int i = 0; i < report.ConformanceReport.Checks.Count; i++)
                        {
                            ExtensionConformanceCheckResult check = report.ConformanceReport.Checks[i];
                            extraDiagnostics.Add(new ExtensionDiagnostic(
                                $"EXT_CONFORMANCE_{check.CheckName.ToUpperInvariant()}",
                                check.Passed ? ExtensionDiagnosticSeverity.Info : ExtensionDiagnosticSeverity.Error,
                                $"{check.CheckName}: {check.Detail}",
                                report.Manifest?.Id ?? pluginId));
                        }
                    }

                    RefreshConflictResolutionsAndDiagnostics(extraDiagnostics);

                    if (report.IsValid && report.ConformanceReport is not null)
                    {
                        StatusText = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Verified '{pluginName}': manifest, SHA-256, and conformance ({report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count}) passed.");
                    }
                    else if (report.IsValid)
                    {
                        StatusText = currentTarget.RequiresConsent
                            ? $"Verified '{pluginName}': manifest, API compatibility, and SHA-256 integrity passed. Grant trust consent to run live conformance checks."
                            : $"Verified '{pluginName}': manifest, API compatibility, and SHA-256 integrity passed.";
                    }
                    else
                    {
                        StatusText = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Verification failed for '{pluginName}' ({report.Diagnostics.Count} diagnostic(s)).");
                    }
                });

                return report;
            }
            catch (OperationCanceledException)
            {
                RunOnUi(() => StatusText = $"Verification cancelled for '{pluginName}'.");
                return null;
            }
            catch (Exception ex)
            {
                var errorDiag = new ExtensionDiagnostic(
                    "EXT_VERIFY_EXCEPTION",
                    ExtensionDiagnosticSeverity.Error,
                    $"Unexpected error verifying '{pluginName}': {ex.Message}",
                    pluginId,
                    ex.StackTrace);
                RunOnUi(() =>
                {
                    RefreshConflictResolutionsAndDiagnostics(new[] { errorDiag });
                    StatusText = $"Verification error for '{pluginName}': {ex.Message}";
                });
                return null;
            }
            finally
            {
                RunOnUi(() => IsBusy = false);
            }
        }

        public async Task<PluginPackageVerificationReport?> RunSelectedPluginConformanceAsync(
            CancellationToken cancellationToken = default)
        {
            if (_disposed || SelectedPlugin is null)
            {
                return null;
            }

            PluginItemViewModel target = SelectedPlugin;
            if (target.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                StatusText = $"Legacy decryption plugin '{target.Name}' does not have an SDK extension.json manifest to verify.";
                return null;
            }

            if (string.IsNullOrWhiteSpace(target.PackageRootDirectory))
            {
                StatusText = $"Plugin '{target.Name}' has no package directory on disk.";
                return null;
            }

            string packageDir = target.PackageRootDirectory;
            string pluginName = target.Name;
            string pluginId = target.Id;
            bool includeOutOfProcess = target.IsOutOfProcessIsolated
                || target.UnderlyingEntry.HasInProcessConsent
                || target.Status == PluginRuntimeStatus.Loaded;

            try
            {
                RunOnUi(() =>
                {
                    IsBusy = true;
                    StatusText = $"Running full SDK conformance verification for '{pluginName}'...";
                });

                PluginPackageVerificationReport report = await Task.Run(
                    () => _runtimeManager.VerifyPackageFullConformanceAsync(
                        packageDir,
                        _requireIntegrityCheck,
                        includeOutOfProcessRoundtrip: includeOutOfProcess,
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                RunOnUi(() =>
                {
                    LastVerificationReport = report;
                    PluginItemViewModel? currentTarget = FindPluginById(pluginId) ?? target;
                    currentTarget.ApplyVerificationReport(report);
                    OnPropertyChanged(nameof(SelectedPluginIntegrityStatusSummary));
                    OnPropertyChanged(nameof(SelectedPluginConformanceStatusSummary));

                    var extraDiagnostics = new List<ExtensionDiagnostic>(report.Diagnostics);
                    if (report.ConformanceReport is not null)
                    {
                        for (int i = 0; i < report.ConformanceReport.Checks.Count; i++)
                        {
                            ExtensionConformanceCheckResult check = report.ConformanceReport.Checks[i];
                            extraDiagnostics.Add(new ExtensionDiagnostic(
                                $"EXT_CONFORMANCE_{check.CheckName.ToUpperInvariant()}",
                                check.Passed ? ExtensionDiagnosticSeverity.Info : ExtensionDiagnosticSeverity.Error,
                                $"{check.CheckName}: {check.Detail}",
                                report.Manifest?.Id ?? pluginId));
                        }
                    }

                    RefreshConflictResolutionsAndDiagnostics(extraDiagnostics);

                    if (report.IsValid && report.ConformanceReport is not null)
                    {
                        StatusText = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Conformance passed for '{pluginName}' ({report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count} checks).");
                    }
                    else if (report.ConformanceReport is not null)
                    {
                        StatusText = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Conformance failed for '{pluginName}' ({report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count} passed).");
                    }
                    else
                    {
                        StatusText = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Conformance verification failed for '{pluginName}' ({report.Diagnostics.Count} diagnostic(s)).");
                    }
                });

                return report;
            }
            catch (OperationCanceledException)
            {
                RunOnUi(() => StatusText = $"Conformance verification cancelled for '{pluginName}'.");
                return null;
            }
            catch (Exception ex)
            {
                var errorDiag = new ExtensionDiagnostic(
                    "EXT_CONFORMANCE_EXCEPTION",
                    ExtensionDiagnosticSeverity.Error,
                    $"Unexpected error running conformance for '{pluginName}': {ex.Message}",
                    pluginId,
                    ex.StackTrace);
                RunOnUi(() =>
                {
                    RefreshConflictResolutionsAndDiagnostics(new[] { errorDiag });
                    StatusText = $"Conformance error for '{pluginName}': {ex.Message}";
                });
                return null;
            }
            finally
            {
                RunOnUi(() => IsBusy = false);
            }
        }

        public string EnsureAndGetUserPluginsDirectory()
        {
            string dir = OpenPluginsDirectoryPath;
            Directory.CreateDirectory(dir);
            return dir;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _verifySelectedPluginCommand.Cancel();
            _runSelectedPluginConformanceCommand.Cancel();
            _addPluginDirectoryCommand.Cancel();

            if (_ownsRuntimeManager)
            {
                try
                {
                    _runtimeManager.Dispose();
                }
                catch
                {
                }
            }
        }

        private PluginOperationResult? EnablePluginCore(string pluginId, bool grantInProcessConsent)
        {
            HashSet<string> providersBefore = CaptureActiveDecryptionSignature();

            try
            {
                PluginOperationResult result = _runtimeManager.EnablePlugin(
                    pluginId,
                    grantInProcessConsent: grantInProcessConsent,
                    requireIntegrityCheck: _requireIntegrityCheck);

                RefreshFromManager(pluginId);

                PluginItemViewModel? refreshed = FindPluginById(pluginId);
                if (result.Success)
                {
                    PendingConsentPlugin = null;
                }
                else if (refreshed is not null && refreshed.Status == PluginRuntimeStatus.AwaitingConsent)
                {
                    PendingConsentPlugin = refreshed;
                }
                else
                {
                    PendingConsentPlugin = null;
                }

                if (DecryptionSignatureChanged(providersBefore)
                    || (refreshed is not null
                        && (refreshed.UnderlyingEntry.RegisteredProviderIds.Count > 0
                            || refreshed.UnderlyingEntry.RegisteredVariantAdapterIds.Count > 0)))
                {
                    HasDecryptionPluginsChanged = true;
                }

                StatusText = result.Message;
                return result;
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to enable plugin '{pluginId}': {ex.Message}";
                return null;
            }
        }

        private async Task PickAndAddPluginDirectoryAsync()
        {
            if (PickFolderAsync is null)
            {
                StatusText = "Folder picker is unavailable in this host.";
                return;
            }

            string? picked = await PickFolderAsync("Select Plugin Search Folder", OpenPluginsDirectoryPath);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                await AddPluginDirectoryAsync(picked);
            }
        }

        private void OpenUserPluginsFolder()
        {
            try
            {
                string dir = EnsureAndGetUserPluginsDirectory();
                OpenFolderInShell?.Invoke(dir);
                StatusText = $"Opened user plugins folder: {dir}";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to open user plugins folder: {ex.Message}";
            }
        }

        private void OpenSelectedPackageFolder()
        {
            string? dir = SelectedPlugin?.PackageRootDirectory;
            if (string.IsNullOrWhiteSpace(dir))
            {
                return;
            }

            try
            {
                if (!Directory.Exists(dir))
                {
                    StatusText = $"Package folder no longer exists: {dir}";
                    return;
                }

                OpenFolderInShell?.Invoke(dir);
                StatusText = $"Opened package folder: {dir}";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to open package folder: {ex.Message}";
            }
        }

        private bool CanConfirmTrustInProcessConsent()
        {
            if (IsBusy || _disposed)
            {
                return false;
            }

            return PendingConsentPlugin is not null
                || SelectedPlugin is { Status: PluginRuntimeStatus.AwaitingConsent };
        }

        private void SyncPendingConsentForSelection(PluginItemViewModel? selection)
        {
            if (selection is not null && selection.Status == PluginRuntimeStatus.AwaitingConsent)
            {
                PendingConsentPlugin = selection;
            }
            else if (PendingConsentPlugin is not null
                && (selection is null || !string.Equals(PendingConsentPlugin.Id, selection.Id, StringComparison.OrdinalIgnoreCase)))
            {
                PendingConsentPlugin = null;
            }
        }

        private void ApplyFilter(string? preferredSelectedPluginId)
        {
            string query = _searchText.Trim();
            string statusFilter = SelectedStatusFilter;

            var filtered = new List<PluginItemViewModel>(_allPlugins.Count);
            for (int i = 0; i < _allPlugins.Count; i++)
            {
                PluginItemViewModel item = _allPlugins[i];
                if (!MatchesStatusFilter(item, statusFilter))
                {
                    continue;
                }

                if (!item.MatchesSearch(query))
                {
                    continue;
                }

                filtered.Add(item);
            }

            _filteredPlugins.ReplaceAll(filtered);
            OnPropertyChanged(nameof(HasNoPlugins));

            PluginItemViewModel? nextSelection = null;
            if (!string.IsNullOrWhiteSpace(preferredSelectedPluginId))
            {
                nextSelection = FilteredPlugins.FirstOrDefault(
                    p => string.Equals(p.Id, preferredSelectedPluginId, StringComparison.OrdinalIgnoreCase));
            }

            nextSelection ??= FilteredPlugins.Count > 0 ? FilteredPlugins[0] : null;
            SelectedPlugin = nextSelection;
        }

        private static bool MatchesStatusFilter(PluginItemViewModel item, string statusFilter)
        {
            if (string.Equals(statusFilter, FilterAll, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(statusFilter, FilterLoaded, StringComparison.OrdinalIgnoreCase))
            {
                return item.Status == PluginRuntimeStatus.Loaded;
            }

            if (string.Equals(statusFilter, FilterDisabled, StringComparison.OrdinalIgnoreCase))
            {
                return item.Status == PluginRuntimeStatus.Disabled;
            }

            if (string.Equals(statusFilter, FilterAwaitingConsent, StringComparison.OrdinalIgnoreCase))
            {
                return item.Status == PluginRuntimeStatus.AwaitingConsent;
            }

            if (string.Equals(statusFilter, FilterOutOfProcess, StringComparison.OrdinalIgnoreCase))
            {
                return item.Status == PluginRuntimeStatus.OutOfProcessReady;
            }

            if (string.Equals(statusFilter, FilterVerificationFailed, StringComparison.OrdinalIgnoreCase))
            {
                return item.Status == PluginRuntimeStatus.VerificationFailed;
            }

            if (string.Equals(statusFilter, FilterFaulted, StringComparison.OrdinalIgnoreCase))
            {
                return item.Status == PluginRuntimeStatus.Faulted;
            }

            if (string.Equals(statusFilter, FilterLegacyDecryption, StringComparison.OrdinalIgnoreCase))
            {
                return item.Origin == PluginOrigin.LegacyDecryptionPlugin
                    || item.Status == PluginRuntimeStatus.LegacyDecryptionLoaded;
            }

            return true;
        }

        private void RefreshDirectories()
        {
            string? previousDir = SelectedPluginDirectory;

            _configuredAdditionalDirectories.Clear();
            PluginHostConfiguration config = _runtimeManager.GetConfigurationSnapshot();
            for (int i = 0; i < config.AdditionalPluginDirectories.Count; i++)
            {
                string raw = config.AdditionalPluginDirectories[i];
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try
                    {
                        _configuredAdditionalDirectories.Add(Path.GetFullPath(raw.Trim()));
                    }
                    catch
                    {
                        _configuredAdditionalDirectories.Add(raw.Trim());
                    }
                }
            }

            IReadOnlyList<string> roots = _runtimeManager.GetDiscoveryDirectories();
            _pluginDirectories.ReplaceAll(roots);

            if (!string.IsNullOrWhiteSpace(previousDir)
                && PluginDirectories.Any(d => string.Equals(d, previousDir, SafePathValidator.PathComparison)))
            {
                SelectedPluginDirectory = PluginDirectories.First(d => string.Equals(d, previousDir, SafePathValidator.PathComparison));
            }
            else
            {
                SelectedPluginDirectory = PluginDirectories.Count > 0 ? PluginDirectories[0] : null;
            }

            OnPropertyChanged(nameof(HasPluginDirectories));
            OnPropertyChanged(nameof(HasNoPluginDirectories));
            OnPropertyChanged(nameof(CanRemoveSelectedPluginDirectory));
        }

        private void RefreshConflictResolutionsAndDiagnostics(IReadOnlyList<ExtensionDiagnostic>? extraDiagnostics)
        {
            var conflicts = new List<ExtensionDiagnosticItemViewModel>();
            var conflictSeen = new HashSet<string>(StringComparer.Ordinal);
            DetectActiveCapabilityConflicts(conflicts, conflictSeen);

            var hostDiagnostics = new List<ExtensionDiagnosticItemViewModel>();
            var diagSeen = new HashSet<string>(StringComparer.Ordinal);

            AppendDiagnostics(_runtimeManager.Diagnostics.Snapshot(), hostDiagnostics, diagSeen, conflicts, conflictSeen);
            AppendDiagnostics(_runtimeManager.Registry.Diagnostics.Snapshot(), hostDiagnostics, diagSeen, conflicts, conflictSeen);

            if (extraDiagnostics is not null)
            {
                AppendDiagnostics(extraDiagnostics, hostDiagnostics, diagSeen, conflicts, conflictSeen);
            }

            for (int i = 0; i < _allPlugins.Count; i++)
            {
                ExtensionDiagnostic? fault = _allPlugins[i].UnderlyingEntry.LastFault;
                if (fault is not null)
                {
                    AppendDiagnostic(fault, hostDiagnostics, diagSeen, conflicts, conflictSeen);
                }
            }

            _conflictResolutions.ReplaceAll(conflicts);
            _hostDiagnostics.ReplaceAll(hostDiagnostics);

            OnPropertyChanged(nameof(HasHostDiagnostics));
            OnPropertyChanged(nameof(HasNoHostDiagnostics));
            OnPropertyChanged(nameof(HasConflictResolutions));
            OnPropertyChanged(nameof(HasNoConflictResolutions));
        }

        private void DetectActiveCapabilityConflicts(
            List<ExtensionDiagnosticItemViewModel> conflicts,
            HashSet<string> conflictSeen)
        {
            ExtensionRegistry registry = _runtimeManager.Registry;
            var grouped = new Dictionary<(ExtensionCapabilityKind Kind, string FormatId), HashSet<string>>();

            for (int i = 0; i < _allPlugins.Count; i++)
            {
                PluginItemViewModel item = _allPlugins[i];
                if (!item.IsEnabled || item.Origin != PluginOrigin.ExtensionPackage)
                {
                    continue;
                }

                for (int c = 0; c < item.Capabilities.Count; c++)
                {
                    ExtensionCapabilityDescriptor cap = item.Capabilities[c].UnderlyingDescriptor;
                    for (int f = 0; f < cap.FormatIds.Count; f++)
                    {
                        string fmt = cap.FormatIds[f];
                        if (string.IsNullOrWhiteSpace(fmt))
                        {
                            continue;
                        }

                        var key = (cap.CapabilityKind, fmt.Trim().ToLowerInvariant());
                        if (!grouped.TryGetValue(key, out HashSet<string>? ids))
                        {
                            ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            grouped[key] = ids;
                        }

                        ids.Add(item.Id);
                    }
                }
            }

            foreach (KeyValuePair<(ExtensionCapabilityKind Kind, string FormatId), HashSet<string>> kvp in grouped)
            {
                if (kvp.Value.Count < 2)
                {
                    continue;
                }

                _ = registry.ResolveCapability(kvp.Key.Kind, kvp.Key.FormatId, out ExtensionConflictResolution? resolution);
                if (resolution?.Diagnostic is not null)
                {
                    string key = FormatDiagnosticKey(resolution.Diagnostic);
                    if (conflictSeen.Add(key))
                    {
                        conflicts.Add(new ExtensionDiagnosticItemViewModel(resolution.Diagnostic));
                    }
                }
            }
        }

        private void AppendDiagnostics(
            IReadOnlyList<ExtensionDiagnostic> diagnostics,
            List<ExtensionDiagnosticItemViewModel> hostDiagnostics,
            HashSet<string> diagSeen,
            List<ExtensionDiagnosticItemViewModel> conflicts,
            HashSet<string> conflictSeen)
        {
            for (int i = 0; i < diagnostics.Count; i++)
            {
                AppendDiagnostic(diagnostics[i], hostDiagnostics, diagSeen, conflicts, conflictSeen);
            }
        }

        private void AppendDiagnostic(
            ExtensionDiagnostic diag,
            List<ExtensionDiagnosticItemViewModel> hostDiagnostics,
            HashSet<string> diagSeen,
            List<ExtensionDiagnosticItemViewModel> conflicts,
            HashSet<string> conflictSeen)
        {
            string key = FormatDiagnosticKey(diag);
            if (diagSeen.Add(key))
            {
                hostDiagnostics.Add(new ExtensionDiagnosticItemViewModel(diag));
            }

            if (string.Equals(diag.Code, "EXT_CAPABILITY_CONFLICT", StringComparison.Ordinal)
                && conflictSeen.Add(key))
            {
                conflicts.Add(new ExtensionDiagnosticItemViewModel(diag));
            }
        }

        private static string FormatDiagnosticKey(ExtensionDiagnostic diag)
            => $"{diag.Code}|{diag.Severity}|{diag.SourceExtensionId}|{diag.Message}";

        private bool IsConfiguredAdditionalDirectory(string path)
        {
            try
            {
                return _configuredAdditionalDirectories.Contains(Path.GetFullPath(path.Trim()));
            }
            catch
            {
                return _configuredAdditionalDirectories.Contains(path.Trim());
            }
        }

        private PluginItemViewModel? FindPluginById(string pluginId)
        {
            for (int i = 0; i < _allPlugins.Count; i++)
            {
                if (string.Equals(_allPlugins[i].Id, pluginId, StringComparison.OrdinalIgnoreCase))
                {
                    return _allPlugins[i];
                }
            }

            return null;
        }

        private int CountActivePlugins()
        {
            int count = 0;
            for (int i = 0; i < _allPlugins.Count; i++)
            {
                if (_allPlugins[i].IsEnabled)
                {
                    count++;
                }
            }

            return count;
        }

        private void UpdateSummaryBadge()
        {
            int total = _allPlugins.Count;
            int active = CountActivePlugins();
            int awaiting = _allPlugins.Count(static p => p.Status == PluginRuntimeStatus.AwaitingConsent);
            int issues = _allPlugins.Count(static p => p.Status is PluginRuntimeStatus.Faulted or PluginRuntimeStatus.VerificationFailed);

            var parts = new List<string>(3)
            {
                string.Create(CultureInfo.InvariantCulture, $"{active} active")
            };
            if (awaiting > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{awaiting} awaiting consent"));
            }

            if (issues > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{issues} with issues"));
            }

            SummaryBadgeText = string.Create(
                CultureInfo.InvariantCulture,
                $"{total} plugin(s) ({string.Join(", ", parts)})");
        }

        private static HashSet<string> CaptureActiveDecryptionSignature()
        {
            var signature = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<IStreamTransformProvider> providers = DecryptionHelper.GetRegisteredProviders();
            for (int i = 0; i < providers.Count; i++)
            {
                signature.Add("P:" + providers[i].Id);
            }

            IReadOnlyList<Adapters.IGameVariantAdapter> adapters = DecryptionHelper.GetRegisteredVariantAdapters();
            for (int i = 0; i < adapters.Count; i++)
            {
                signature.Add("A:" + adapters[i].Id);
            }

            return signature;
        }

        private static bool DecryptionSignatureChanged(HashSet<string> before)
        {
            HashSet<string> after = CaptureActiveDecryptionSignature();
            return !before.SetEquals(after);
        }

        private void NotifyAllCommands()
        {
            _reloadPluginsCommand.NotifyCanExecuteChanged();
            _enableSelectedPluginCommand.NotifyCanExecuteChanged();
            _disableSelectedPluginCommand.NotifyCanExecuteChanged();
            _confirmTrustInProcessConsentCommand.NotifyCanExecuteChanged();
            _cancelTrustInProcessConsentCommand.NotifyCanExecuteChanged();
            _addPluginDirectoryCommand.NotifyCanExecuteChanged();
            _removeSelectedPluginDirectoryCommand.NotifyCanExecuteChanged();
            _verifySelectedPluginCommand.NotifyCanExecuteChanged();
            _runSelectedPluginConformanceCommand.NotifyCanExecuteChanged();
            _openPluginsDirectoryCommand.NotifyCanExecuteChanged();
            _openSelectedPackageDirectoryCommand.NotifyCanExecuteChanged();
            _closeCommand.NotifyCanExecuteChanged();
        }

        private void RunOnUi(Action action)
        {
            if (DispatchToUi is not null)
            {
                DispatchToUi(action);
            }
            else
            {
                action();
            }
        }
    }
}
