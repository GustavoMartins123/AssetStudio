#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Preview.Pipeline
{
    public sealed class PreviewProviderRegistry : IPreviewProviderRegistry
    {
        private sealed class RegistrySnapshot
        {
            public static readonly RegistrySnapshot Empty = new(
                Array.Empty<IPreviewProvider>(),
                new Dictionary<string, IPreviewProvider>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal));

            public RegistrySnapshot(
                IPreviewProvider[] providers,
                Dictionary<string, IPreviewProvider> byId,
                Dictionary<string, string> pinnedProviders)
            {
                Providers = providers;
                ById = byId;
                PinnedProviders = pinnedProviders;
            }

            public IPreviewProvider[] Providers { get; }
            public Dictionary<string, IPreviewProvider> ById { get; }
            public Dictionary<string, string> PinnedProviders { get; }
        }

        private readonly object _writeLock = new();
        private volatile RegistrySnapshot _snapshot = RegistrySnapshot.Empty;

        public event EventHandler<PreviewProviderRegistryChangedEventArgs>? RegistryChanged;

        public int Count => _snapshot.Providers.Length;

        public IReadOnlyList<IPreviewProvider> GetProvidersSnapshot() => _snapshot.Providers;

        public bool TryGetProvider(string providerId, out IPreviewProvider? provider)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                provider = null;
                return false;
            }

            return _snapshot.ById.TryGetValue(providerId, out provider);
        }

        public void Register(IPreviewProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            var descriptor = provider.Descriptor ?? throw new ArgumentException("Provider descriptor cannot be null.", nameof(provider));
            if (string.IsNullOrWhiteSpace(descriptor.ProviderId))
            {
                throw new ArgumentException("ProviderId cannot be null or whitespace.", nameof(provider));
            }

            string providerId = descriptor.ProviderId;
            lock (_writeLock)
            {
                var current = _snapshot;
                var nextById = new Dictionary<string, IPreviewProvider>(current.ById, StringComparer.Ordinal)
                {
                    [providerId] = provider
                };
                var nextProviders = BuildOrderedProviderArray(nextById);
                var nextPins = new Dictionary<string, string>(current.PinnedProviders, StringComparer.Ordinal);
                _snapshot = new RegistrySnapshot(nextProviders, nextById, nextPins);
            }

            RaiseRegistryChanged("Register", providerId);
        }

        public bool Unregister(string providerId)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                return false;
            }

            bool removed;
            lock (_writeLock)
            {
                var current = _snapshot;
                if (!current.ById.ContainsKey(providerId))
                {
                    return false;
                }

                var nextById = new Dictionary<string, IPreviewProvider>(current.ById, StringComparer.Ordinal);
                removed = nextById.Remove(providerId);
                var nextProviders = BuildOrderedProviderArray(nextById);
                var nextPins = new Dictionary<string, string>(current.PinnedProviders, StringComparer.Ordinal);
                _snapshot = new RegistrySnapshot(nextProviders, nextById, nextPins);
            }

            if (removed)
            {
                RaiseRegistryChanged("Unregister", providerId);
            }

            return removed;
        }

        public void ReplaceByPrefix(string idPrefix, IEnumerable<IPreviewProvider> providers)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(idPrefix);
            ArgumentNullException.ThrowIfNull(providers);

            var replacementList = new List<IPreviewProvider>();
            foreach (var provider in providers)
            {
                if (provider == null)
                {
                    throw new ArgumentException("Provider collection cannot contain null elements.", nameof(providers));
                }

                var descriptor = provider.Descriptor ?? throw new ArgumentException("Provider descriptor cannot be null.", nameof(providers));
                if (string.IsNullOrWhiteSpace(descriptor.ProviderId))
                {
                    throw new ArgumentException("ProviderId cannot be null or whitespace.", nameof(providers));
                }

                replacementList.Add(provider);
            }

            lock (_writeLock)
            {
                var current = _snapshot;
                var nextById = new Dictionary<string, IPreviewProvider>(current.ById.Count + replacementList.Count, StringComparer.Ordinal);
                foreach (var kvp in current.ById)
                {
                    if (!kvp.Key.StartsWith(idPrefix, StringComparison.Ordinal))
                    {
                        nextById[kvp.Key] = kvp.Value;
                    }
                }

                for (int i = 0; i < replacementList.Count; i++)
                {
                    var p = replacementList[i];
                    nextById[p.Descriptor.ProviderId] = p;
                }

                var nextProviders = BuildOrderedProviderArray(nextById);
                var nextPins = new Dictionary<string, string>(current.PinnedProviders, StringComparer.Ordinal);
                _snapshot = new RegistrySnapshot(nextProviders, nextById, nextPins);
            }

            RaiseRegistryChanged("ReplaceByPrefix", idPrefix);
        }

        public void SetPinnedProvider(string capabilityOrAssetKey, string? providerId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(capabilityOrAssetKey);

            lock (_writeLock)
            {
                var current = _snapshot;
                var nextPins = new Dictionary<string, string>(current.PinnedProviders, StringComparer.Ordinal);
                if (string.IsNullOrWhiteSpace(providerId))
                {
                    if (!nextPins.Remove(capabilityOrAssetKey))
                    {
                        return;
                    }
                }
                else
                {
                    nextPins[capabilityOrAssetKey] = providerId;
                }

                _snapshot = new RegistrySnapshot(current.Providers, current.ById, nextPins);
            }

            RaiseRegistryChanged("SetPinnedProvider", providerId);
        }

        public string? GetPinnedProvider(string capabilityOrAssetKey)
        {
            if (string.IsNullOrWhiteSpace(capabilityOrAssetKey))
            {
                return null;
            }

            return _snapshot.PinnedProviders.TryGetValue(capabilityOrAssetKey, out var providerId)
                ? providerId
                : null;
        }

        public IReadOnlyList<ResolvedPreviewCandidate> ResolveCandidates(
            PreviewResolutionRequest request,
            PreviewCapabilityContext capabilityContext)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(capabilityContext);

            var snapshot = _snapshot;
            if (snapshot.Providers.Length == 0)
            {
                return Array.Empty<ResolvedPreviewCandidate>();
            }

            var effectiveClassId = capabilityContext.EffectiveClassId;
            if (effectiveClassId == ClassIDType.UnknownType)
            {
                effectiveClassId = request.Identity.ClassId;
            }

            var pinnedProviderId = ResolveEffectivePinnedProviderId(snapshot.PinnedProviders, request, capabilityContext, effectiveClassId);
            var matched = new List<ResolvedPreviewCandidate>();

            var providers = snapshot.Providers;
            for (int i = 0; i < providers.Length; i++)
            {
                var provider = providers[i];
                var descriptor = provider.Descriptor;
                var supported = descriptor.SupportedClassIds;
                if (supported != null
                    && supported.Count > 0
                    && effectiveClassId != ClassIDType.UnknownType
                    && !supported.Contains(effectiveClassId))
                {
                    continue;
                }

                PreviewCapabilityVerdict verdict;
                try
                {
                    verdict = provider.EvaluateCapability(capabilityContext);
                }
                catch
                {
                    continue;
                }

                if (!verdict.CanHandle)
                {
                    continue;
                }

                bool isPinned = pinnedProviderId != null
                    && string.Equals(descriptor.ProviderId, pinnedProviderId, StringComparison.Ordinal);
                matched.Add(new ResolvedPreviewCandidate(provider, verdict, isPinned));
            }

            if (matched.Count <= 1)
            {
                return matched;
            }

            matched.Sort(static (left, right) =>
            {
                int pinCompare = right.IsPinned.CompareTo(left.IsPinned);
                if (pinCompare != 0)
                {
                    return pinCompare;
                }

                int priorityCompare = right.Provider.Descriptor.Priority.CompareTo(left.Provider.Descriptor.Priority);
                if (priorityCompare != 0)
                {
                    return priorityCompare;
                }

                int specificityCompare = right.Verdict.Specificity.CompareTo(left.Verdict.Specificity);
                if (specificityCompare != 0)
                {
                    return specificityCompare;
                }

                return StringComparer.Ordinal.Compare(
                    left.Provider.Descriptor.ProviderId,
                    right.Provider.Descriptor.ProviderId);
            });

            return matched;
        }

        private static string? ResolveEffectivePinnedProviderId(
            Dictionary<string, string> pinnedProviders,
            PreviewResolutionRequest request,
            PreviewCapabilityContext capabilityContext,
            ClassIDType effectiveClassId)
        {
            if (pinnedProviders.Count == 0)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(request.CapabilityPinKey)
                && pinnedProviders.TryGetValue(request.CapabilityPinKey, out var byCapabilityKey))
            {
                return byCapabilityKey;
            }

            if (!string.IsNullOrWhiteSpace(request.Identity.AssetUniqueId)
                && pinnedProviders.TryGetValue(request.Identity.AssetUniqueId, out var byAssetKey))
            {
                return byAssetKey;
            }

            if (!string.IsNullOrWhiteSpace(capabilityContext.FileExtension)
                && pinnedProviders.TryGetValue(capabilityContext.FileExtension, out var byExtension))
            {
                return byExtension;
            }

            if (effectiveClassId != ClassIDType.UnknownType
                && pinnedProviders.TryGetValue(effectiveClassId.ToString(), out var byClass))
            {
                return byClass;
            }

            return null;
        }

        private static IPreviewProvider[] BuildOrderedProviderArray(Dictionary<string, IPreviewProvider> byId)
        {
            if (byId.Count == 0)
            {
                return Array.Empty<IPreviewProvider>();
            }

            var array = new IPreviewProvider[byId.Count];
            int idx = 0;
            foreach (var provider in byId.Values)
            {
                array[idx++] = provider;
            }

            Array.Sort(array, static (left, right) =>
            {
                int priorityCompare = right.Descriptor.Priority.CompareTo(left.Descriptor.Priority);
                if (priorityCompare != 0)
                {
                    return priorityCompare;
                }

                return StringComparer.Ordinal.Compare(left.Descriptor.ProviderId, right.Descriptor.ProviderId);
            });

            return array;
        }

        private void RaiseRegistryChanged(string reason, string? providerId)
        {
            RegistryChanged?.Invoke(this, new PreviewProviderRegistryChangedEventArgs(reason, providerId));
        }
    }
}
