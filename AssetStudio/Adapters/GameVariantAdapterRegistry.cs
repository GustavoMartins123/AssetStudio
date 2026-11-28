#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio.Adapters
{
    /// <summary>
    /// Thread-safe, isolated registry for modular game variant adapters.
    /// Standard plaintext Unity files bypass all adapters unless an adapter explicitly opts into overriding them.
    /// </summary>
    public sealed class GameVariantAdapterRegistry
    {
        private readonly object syncLock = new();
        private readonly List<IGameVariantAdapter> adapters = new();

        public void Register(IGameVariantAdapter adapter)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            if (string.IsNullOrWhiteSpace(adapter.Id))
            {
                throw new ArgumentException("Adapter Id must be non-empty.", nameof(adapter));
            }

            lock (syncLock)
            {
                if (adapters.Any(a => string.Equals(a.Id, adapter.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException($"Game variant adapter '{adapter.Id}' is already registered.");
                }

                adapters.Add(adapter);
                adapters.Sort(static (a, b) => a.Priority.CompareTo(b.Priority));
            }
        }

        public bool Unregister(string adapterId)
        {
            if (string.IsNullOrWhiteSpace(adapterId))
            {
                return false;
            }

            lock (syncLock)
            {
                return adapters.RemoveAll(a => string.Equals(a.Id, adapterId, StringComparison.OrdinalIgnoreCase)) > 0;
            }
        }

        public IReadOnlyList<IGameVariantAdapter> GetAll()
        {
            lock (syncLock)
            {
                return adapters.Count == 0 ? Array.Empty<IGameVariantAdapter>() : adapters.ToArray();
            }
        }

        public bool TryGetById(string adapterId, out IGameVariantAdapter? adapter)
        {
            adapter = null;
            if (string.IsNullOrWhiteSpace(adapterId))
            {
                return false;
            }

            lock (syncLock)
            {
                adapter = adapters.FirstOrDefault(a => string.Equals(a.Id, adapterId, StringComparison.OrdinalIgnoreCase));
                return adapter != null;
            }
        }

        public static bool IsPlaintextUnityHeader(ReadOnlySpan<byte> header, long totalLength)
        {
            return UnityHeaderProbe.TryParseUnityBundleHeader(header, 0, totalLength, out _, out _, out _, out _, requireStrictValidation: true)
                || UnityHeaderProbe.IsSerializedFileHeader(header, totalLength);
        }

        public (IGameVariantAdapter? Adapter, GameVariantMatch Match) ResolveAdapter(
            in GameVariantProbeContext context,
            string? explicitAdapterId = null)
        {
            var snapshot = GetAll();
            if (!string.IsNullOrWhiteSpace(explicitAdapterId))
            {
                var selected = snapshot.FirstOrDefault(a => string.Equals(a.Id, explicitAdapterId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new GameVariantAdapterException(explicitAdapterId, $"Requested game variant adapter '{explicitAdapterId}' is not registered.");

                if (context.IsPlaintextUnity && !selected.AllowPlaintextUnityOverride)
                {
                    return (null, GameVariantMatch.NoMatch("Input is already a standard plaintext Unity file."));
                }

                var explicitMatch = selected.Probe(in context);
                if (!explicitMatch.IsMatch)
                {
                    throw new GameVariantAdapterException(selected.Id, $"Adapter '{selected.Id}' did not match '{context.FileName}': {explicitMatch.Reason}");
                }

                return (selected, explicitMatch);
            }

            if (context.IsPlaintextUnity)
            {
                return (null, GameVariantMatch.NoMatch("Standard plaintext Unity input bypasses modular adapters."));
            }

            var matches = new List<(IGameVariantAdapter Adapter, GameVariantMatch Match)>();
            foreach (var candidate in snapshot)
            {
                var match = candidate.Probe(in context);
                if (match.IsMatch)
                {
                    matches.Add((candidate, match));
                }
            }

            if (matches.Count == 0)
            {
                return (null, GameVariantMatch.NoMatch());
            }

            int bestPriority = matches.Min(m => m.Adapter.Priority);
            var topMatches = matches.Where(m => m.Adapter.Priority == bestPriority).ToList();
            if (topMatches.Count > 1)
            {
                throw new AmbiguousGameVariantAdapterException(topMatches.Select(m => m.Adapter.Id).ToArray());
            }

            return topMatches[0];
        }

        public Stream? TryOpenStream(
            Stream source,
            string filePath,
            out GameVariantAdapterDiagnostic diagnostic,
            GameVariantSecretContext? secrets = null,
            string? explicitAdapterId = null,
            string? declaredEngineVersion = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            long originalPos = source.CanSeek ? source.Position : 0;

            int probeSize = source.CanSeek ? (int)Math.Min(256, Math.Max(0, source.Length - originalPos)) : 0;
            byte[] headerBytes = probeSize > 0 ? new byte[probeSize] : Array.Empty<byte>();
            if (probeSize > 0)
            {
                int read = 0;
                while (read < probeSize)
                {
                    int n = source.Read(headerBytes, read, probeSize - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < probeSize)
                {
                    Array.Resize(ref headerBytes, read);
                }
                source.Position = originalPos;
            }

            long totalLength = source.CanSeek ? source.Length : headerBytes.Length;
            bool isPlaintextUnity = IsPlaintextUnityHeader(headerBytes, totalLength);
            var probeContext = new GameVariantProbeContext(filePath, totalLength, headerBytes, isPlaintextUnity);

            var (adapter, match) = ResolveAdapter(in probeContext, explicitAdapterId);
            if (adapter == null)
            {
                diagnostic = new GameVariantAdapterDiagnostic(
                    adapterId: explicitAdapterId ?? "none",
                    adapterVersion: "0",
                    matched: false,
                    succeeded: true,
                    summary: match.Reason,
                    secretsToRedact: secrets);
                return null;
            }

            if (!string.IsNullOrWhiteSpace(declaredEngineVersion)
                && !adapter.SupportedVersions.Contains(declaredEngineVersion))
            {
                string msg = $"Adapter '{adapter.Id}' v{adapter.AdapterVersion} does not support engine version '{declaredEngineVersion}' (supported: {adapter.SupportedVersions.MinUnityVersion ?? "*"}..{adapter.SupportedVersions.MaxUnityVersion ?? "*"}).";
                diagnostic = new GameVariantAdapterDiagnostic(adapter.Id, adapter.AdapterVersion, true, false, msg, msg, secrets);
                throw new GameVariantAdapterException(adapter.Id, msg, secrets);
            }

            try
            {
                if (source.CanSeek)
                {
                    source.Position = originalPos;
                }

                var openContext = new GameVariantOpenContext(filePath, source, secrets, declaredEngineVersion);
                var transformed = adapter.OpenTransformedStream(openContext);
                if (transformed == null)
                {
                    string msg = $"Adapter '{adapter.Id}' matched '{probeContext.FileName}' but returned a null stream.";
                    diagnostic = new GameVariantAdapterDiagnostic(adapter.Id, adapter.AdapterVersion, true, false, msg, msg, secrets);
                    throw new GameVariantAdapterException(adapter.Id, msg, secrets);
                }

                if (!ValidateTransformedUnityHeader(transformed, out var headerSummary))
                {
                    transformed.Dispose();
                    if (source.CanSeek)
                    {
                        source.Position = originalPos;
                    }
                    string msg = $"Adapter '{adapter.Id}' produced output that is not a valid Unity bundle or SerializedFile (wrong key or unsupported variant revision).";
                    diagnostic = new GameVariantAdapterDiagnostic(adapter.Id, adapter.AdapterVersion, true, false, msg, msg, secrets);
                    throw new GameVariantAdapterException(adapter.Id, msg, secrets);
                }

                transformed.Position = 0;
                diagnostic = new GameVariantAdapterDiagnostic(
                    adapter.Id,
                    adapter.AdapterVersion,
                    matched: true,
                    succeeded: true,
                    summary: $"Adapter '{adapter.Id}' v{adapter.AdapterVersion} opened '{probeContext.FileName}' as {headerSummary} ({match.Reason}).",
                    secretsToRedact: secrets);
                return transformed;
            }
            catch (GameVariantAdapterException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (source.CanSeek)
                {
                    source.Position = originalPos;
                }
                string redacted = GameVariantSecretRedactor.Redact(ex.Message, secrets);
                diagnostic = new GameVariantAdapterDiagnostic(
                    adapter.Id,
                    adapter.AdapterVersion,
                    matched: true,
                    succeeded: false,
                    summary: $"Adapter '{adapter.Id}' failed to open '{probeContext.FileName}'.",
                    errorMessage: redacted,
                    secretsToRedact: secrets);
                throw new GameVariantAdapterException(adapter.Id, $"Adapter '{adapter.Id}' failed: {redacted}", secrets);
            }
        }

        /// <summary>
        /// Bridges this modular registry into <see cref="DecryptionHelper.RegisterProvider"/> without altering standard Unity paths.
        /// </summary>
        public IStreamTransformProvider CreateStreamTransformProvider(
            string providerId = "ModularVariantAdapterRegistry",
            int priority = 150,
            Func<GameVariantSecretContext?>? secretsProvider = null,
            Func<string?>? explicitAdapterIdProvider = null,
            Action<GameVariantAdapterDiagnostic>? onDiagnostic = null)
        {
            return new GameVariantStreamTransformProvider(this, providerId, priority, secretsProvider, explicitAdapterIdProvider, onDiagnostic);
        }

        private static bool ValidateTransformedUnityHeader(Stream candidate, out string summary)
        {
            summary = string.Empty;
            if (!candidate.CanRead || !candidate.CanSeek || candidate.Length < 20)
            {
                return false;
            }

            candidate.Position = 0;
            int len = (int)Math.Min(256, candidate.Length);
            Span<byte> buf = stackalloc byte[len];
            int read = 0;
            while (read < len)
            {
                int n = candidate.Read(buf.Slice(read));
                if (n <= 0) break;
                read += n;
            }

            if (read < 20)
            {
                return false;
            }

            var span = buf.Slice(0, read);
            if (UnityHeaderProbe.TryParseUnityBundleHeader(span, 0, candidate.Length, out var sig, out _, out var ver, out _, requireStrictValidation: true))
            {
                summary = string.IsNullOrWhiteSpace(ver) ? sig : $"{sig} ({ver})";
                return true;
            }

            if (UnityHeaderProbe.IsSerializedFileHeader(span, candidate.Length))
            {
                summary = "Unity SerializedFile";
                return true;
            }

            return false;
        }

        private sealed class GameVariantStreamTransformProvider : IStreamTransformProvider
        {
            private readonly GameVariantAdapterRegistry registry;
            private readonly Func<GameVariantSecretContext?>? secretsProvider;
            private readonly Func<string?>? explicitAdapterIdProvider;
            private readonly Action<GameVariantAdapterDiagnostic>? onDiagnostic;

            public GameVariantStreamTransformProvider(
                GameVariantAdapterRegistry registry,
                string id,
                int priority,
                Func<GameVariantSecretContext?>? secretsProvider,
                Func<string?>? explicitAdapterIdProvider,
                Action<GameVariantAdapterDiagnostic>? onDiagnostic)
            {
                this.registry = registry;
                Id = id;
                Priority = priority;
                this.secretsProvider = secretsProvider;
                this.explicitAdapterIdProvider = explicitAdapterIdProvider;
                this.onDiagnostic = onDiagnostic;
            }

            public string Id { get; }
            public int Priority { get; }

            public Stream? TryTransform(Stream stream, string filePath, ReadOnlySpan<byte> initialHeader)
            {
                if (IsPlaintextUnityHeader(initialHeader, stream.CanSeek ? stream.Length : initialHeader.Length))
                {
                    return null;
                }

                var secrets = secretsProvider?.Invoke();
                var explicitId = explicitAdapterIdProvider?.Invoke();
                try
                {
                    var result = registry.TryOpenStream(stream, filePath, out var diagnostic, secrets, explicitId);
                    onDiagnostic?.Invoke(diagnostic);
                    return result;
                }
                catch (GameVariantAdapterException ex)
                {
                    var failDiag = new GameVariantAdapterDiagnostic(
                        ex.AdapterId,
                        "1.0",
                        matched: true,
                        succeeded: false,
                        summary: ex.Message,
                        errorMessage: ex.Message,
                        secretsToRedact: secrets);
                    onDiagnostic?.Invoke(failDiag);
                    Logger.Warning(failDiag.Summary);
                    return null;
                }
            }
        }
    }
}
