#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using AssetStudio.Adapters;
using AssetStudio.Containers;

namespace AssetStudio
{
    public sealed class DecryptionProfileCollectionDocument
    {
        [JsonPropertyName("profiles")]
        public List<DecryptionProfile> Profiles { get; set; } = new List<DecryptionProfile>();

        [JsonPropertyName("chunkedCatalogVfs")]
        public List<ChunkedCatalogVfsProfile>? ChunkedCatalogVfs { get; set; }

        [JsonPropertyName("obfuscatedBundleContainers")]
        public List<ObfuscatedBundleProfile>? ObfuscatedBundleContainers { get; set; }
    }

    public static class DecryptionHelper
    {
        public const string UserDataDirectoryVariable = "ASSETSTUDIO_DATA_DIR";

        private static readonly Lazy<JsonSerializerOptions> profileJsonOptionsLazy = new(static () => new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        });

        private static JsonSerializerOptions ProfileJsonOptions => profileJsonOptionsLazy.Value;

        // Read lock-free from many loader threads; written only while catalogLock is held.
        private static readonly ConcurrentDictionary<string, (string BundleName, string Hash, string Crc)> metadataMap =
            new ConcurrentDictionary<string, (string BundleName, string Hash, string Crc)>(StringComparer.OrdinalIgnoreCase);

        // Guarded by catalogLock. A catalog is only marked as loaded AFTER it has been fully parsed,
        // and the lock is held for the whole parse, so concurrent callers either wait for the parse
        // to finish or observe a fully populated metadataMap.
        private static readonly HashSet<string> loadedCatalogs =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly object catalogLock = new object();

        private static readonly object providerLock = new object();
        private static readonly List<DecryptionProfile> registeredProfiles = new List<DecryptionProfile>();
        private static DecryptionProfile[] activeProfilesSnapshot = Array.Empty<DecryptionProfile>();
        private static readonly HashSet<string> registeredChunkedVfsProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> registeredObfuscatedBundleProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> loadedProfileFilePaths = new List<string>();
        private static readonly HashSet<string> loadedProfileFilePathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<IStreamTransformProvider> customProviders = new List<IStreamTransformProvider>();
        private static readonly object localLoadLock = new object();
        private static bool baseLocalProfilesLoaded;
        private static string? loadedUserDataDirectory;
        private static readonly HashSet<string> userDirStreamProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> userDirChunkedVfsProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> userDirObfuscatedBundleProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> userDirLoadedProfileFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> userDirLoadedPluginPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> loadedLocalRoots = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private static readonly Lazy<GameVariantAdapterRegistry> variantAdapterRegistryLazy =
            new Lazy<GameVariantAdapterRegistry>(static () => new GameVariantAdapterRegistry());
        private static readonly HashSet<string> pluginLoadedVariantAdapterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static string? selectedVariantAdapterId;
        private static readonly HashSet<string> loadedPluginAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, LoadedDecryptionPluginRecord> loadedPluginRecords =
            new Dictionary<string, LoadedDecryptionPluginRecord>(StringComparer.OrdinalIgnoreCase);
        private static long pluginGeneration;
        private static IStreamTransformProvider[]? activePipeline;

        public static ReadOnlySpan<byte> EncryptionMagicBytes => "Encryption"u8;

        public static string GetUserDecryptionProfilesDirectory()
            => GetUserDecryptionProfilesDirectory(GetUserDataDirectory());

        public static string GetUserDecryptionPluginsDirectory()
            => GetUserDecryptionPluginsDirectory(GetUserDataDirectory());

        private static string GetUserDecryptionProfilesDirectory(string userDataDirectory)
            => Path.Combine(userDataDirectory, "DecryptionProfiles");

        private static string GetUserVariantProfilesDirectory(string userDataDirectory)
            => Path.Combine(userDataDirectory, "VariantProfiles");

        private static string GetUserDecryptionPluginsDirectory(string userDataDirectory)
            => Path.Combine(userDataDirectory, "Plugins", "Decryption");

        public static string GetUserDataDirectory()
        {
            string? overrideDirectory = Environment.GetEnvironmentVariable(UserDataDirectoryVariable);
            return string.IsNullOrWhiteSpace(overrideDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AssetStudio")
                : overrideDirectory;
        }

        public static string GetAppDecryptionPluginsDirectory()
            => Path.Combine(AppContext.BaseDirectory, "Plugins", "Decryption");

        private static IStreamTransformProvider[] BuildDefaultPipeline()
        {
            var list = new List<IStreamTransformProvider>(7 + customProviders.Count)
            {
                new Block512CatalogTransformProvider(),
                new DeclarativeProfileTransformProvider(GetProfilesSnapshot),
                new OffsetHeaderSkipTransformProvider(),
                new PassphraseCtrTransformProvider(),
                new CompositeStringKeyTransformProvider(),
                new KnownPlaintextXorTransformProvider()
            };
            if (variantAdapterRegistryLazy.IsValueCreated && variantAdapterRegistryLazy.Value.GetAll().Count > 0)
            {
                list.Add(variantAdapterRegistryLazy.Value.CreateStreamTransformProvider(
                    providerId: "ModularVariantAdapterRegistry",
                    priority: 150,
                    explicitAdapterIdProvider: () => SelectedVariantAdapterId));
            }
            list.AddRange(customProviders);
            list.Sort(static (a, b) => a.Priority.CompareTo(b.Priority));
            return list.ToArray();
        }

        private static IStreamTransformProvider[] GetActivePipeline()
        {
            var pipeline = Volatile.Read(ref activePipeline);
            if (pipeline != null)
            {
                return pipeline;
            }

            lock (providerLock)
            {
                pipeline = activePipeline;
                if (pipeline == null)
                {
                    pipeline = BuildDefaultPipeline();
                    Volatile.Write(ref activePipeline, pipeline);
                }
                return pipeline;
            }
        }

        public static GameVariantAdapterRegistry VariantAdapters => variantAdapterRegistryLazy.Value;

        public static string? SelectedVariantAdapterId
        {
            get
            {
                lock (providerLock)
                {
                    return selectedVariantAdapterId;
                }
            }
            set
            {
                lock (providerLock)
                {
                    selectedVariantAdapterId = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                }
            }
        }

        public static IReadOnlyList<IGameVariantAdapter> GetRegisteredVariantAdapters()
            => variantAdapterRegistryLazy.IsValueCreated
                ? variantAdapterRegistryLazy.Value.GetAll()
                : Array.Empty<IGameVariantAdapter>();

        public static void RegisterVariantAdapter(IGameVariantAdapter adapter)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            lock (providerLock)
            {
                var registry = variantAdapterRegistryLazy.Value;
                registry.Unregister(adapter.Id);
                registry.Register(adapter);
                Volatile.Write(ref activePipeline, BuildDefaultPipeline());
            }
        }

        public static bool UnregisterVariantAdapter(string adapterId)
        {
            if (string.IsNullOrWhiteSpace(adapterId))
            {
                return false;
            }

            lock (providerLock)
            {
                bool removed = variantAdapterRegistryLazy.IsValueCreated
                    && variantAdapterRegistryLazy.Value.Unregister(adapterId);
                pluginLoadedVariantAdapterIds.Remove(adapterId);
                if (removed)
                {
                    if (string.Equals(selectedVariantAdapterId, adapterId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedVariantAdapterId = null;
                    }
                    Volatile.Write(ref activePipeline, BuildDefaultPipeline());
                }
                return removed;
            }
        }

        public static IReadOnlyList<IStreamTransformProvider> GetRegisteredProviders()
            => GetActivePipeline();

        public static IReadOnlyList<IStreamTransformProvider> GetCustomProviders()
        {
            lock (providerLock)
            {
                return customProviders.Count == 0
                    ? Array.Empty<IStreamTransformProvider>()
                    : customProviders.ToArray();
            }
        }

        public static IReadOnlyList<DecryptionProfile> GetRegisteredProfiles()
        {
            lock (providerLock)
            {
                if (registeredProfiles.Count == 0)
                {
                    return Array.Empty<DecryptionProfile>();
                }

                var result = new DecryptionProfile[registeredProfiles.Count];
                for (int i = 0; i < registeredProfiles.Count; i++)
                {
                    result[i] = registeredProfiles[i].Clone();
                }
                return result;
            }
        }

        public static void RegisterProvider(IStreamTransformProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            lock (providerLock)
            {
                customProviders.RemoveAll(p => string.Equals(p.Id, provider.Id, StringComparison.OrdinalIgnoreCase));
                customProviders.Add(provider);
                Volatile.Write(ref activePipeline, BuildDefaultPipeline());
            }
        }

        public static bool UnregisterProvider(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return false;
            }

            lock (providerLock)
            {
                bool removed = customProviders.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
                if (removed)
                {
                    Volatile.Write(ref activePipeline, BuildDefaultPipeline());
                }
                return removed;
            }
        }

        public static void RegisterProfile(DecryptionProfile profile)
            => RegisterProfileInternal(profile, trackAsUserDirectory: false);

        private static void RegisterProfileInternal(DecryptionProfile profile, bool trackAsUserDirectory)
        {
            ArgumentNullException.ThrowIfNull(profile);
            var copy = profile.Clone();
            if (string.IsNullOrWhiteSpace(copy.Id))
            {
                copy.Id = $"profile-{Guid.NewGuid():N}".Substring(0, 16);
            }

            lock (providerLock)
            {
                registeredProfiles.RemoveAll(p => string.Equals(p.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
                registeredProfiles.Add(copy);
                if (trackAsUserDirectory)
                {
                    userDirStreamProfileIds.Add(copy.Id);
                }
                else
                {
                    userDirStreamProfileIds.Remove(copy.Id);
                }
                Volatile.Write(ref activeProfilesSnapshot, registeredProfiles.ToArray());
            }
        }

        public static bool RemoveProfile(string id, bool deleteUserFile = false)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return false;
            }

            bool removed;
            lock (providerLock)
            {
                removed = registeredProfiles.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
                userDirStreamProfileIds.Remove(id);
                if (removed)
                {
                    Volatile.Write(ref activeProfilesSnapshot, registeredProfiles.Count == 0
                        ? Array.Empty<DecryptionProfile>()
                        : registeredProfiles.ToArray());
                }
            }

            if (deleteUserFile)
            {
                TryDeleteUserProfileFile(id);
            }

            return removed;
        }

        public static string SaveProfileToUserDirectory(DecryptionProfile profile, string? targetDirectory = null)
        {
            ArgumentNullException.ThrowIfNull(profile);
            var copy = profile.Clone();
            if (string.IsNullOrWhiteSpace(copy.Id))
            {
                copy.Id = $"profile-{DateTime.UtcNow:yyyyMMddHHmmss}";
            }

            RegisterProfile(copy);

            string dir = string.IsNullOrWhiteSpace(targetDirectory)
                ? GetUserDecryptionProfilesDirectory()
                : targetDirectory;
            Directory.CreateDirectory(dir);

            string fileName = BuildSafeProfileFileName(copy.Id) + ".json";
            string fullPath = Path.Combine(dir, fileName);
            string tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            string json = JsonSerializer.Serialize(copy, ProfileJsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, fullPath, overwrite: true);
            return fullPath;
        }

        private static void TryDeleteUserProfileFile(string profileId, string? targetDirectory = null)
        {
            try
            {
                string dir = string.IsNullOrWhiteSpace(targetDirectory)
                    ? GetUserDecryptionProfilesDirectory()
                    : targetDirectory;
                if (!Directory.Exists(dir))
                {
                    return;
                }

                string expectedPath = Path.Combine(dir, BuildSafeProfileFileName(profileId) + ".json");
                if (File.Exists(expectedPath))
                {
                    File.Delete(expectedPath);
                    return;
                }

                // Also scan user directory in case the profile lived under a custom filename
                foreach (var jsonFile in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
                {
                    var items = TryDeserializeProfilesFile(jsonFile);
                    if (items.Count == 1 && string.Equals(items[0].Id, profileId, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(jsonFile);
                        break;
                    }
                }
            }
            catch
            {
            }
        }

        private static string BuildSafeProfileFileName(string id)
        {
            var sb = new StringBuilder(id.Length);
            foreach (char c in id.Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append('_');
                }
            }
            return sb.Length > 0 ? sb.ToString() : "profile";
        }

        public static IReadOnlyList<string> GetLoadedProfileFilePaths()
        {
            lock (providerLock)
            {
                return loadedProfileFilePaths.Count == 0
                    ? Array.Empty<string>()
                    : loadedProfileFilePaths.ToArray();
            }
        }

        public static int LoadProfilesFromFile(string jsonFilePath)
            => LoadProfilesFromFileInternal(jsonFilePath, trackAsUserDirectory: false);

        private static int LoadProfilesFromFileInternal(string jsonFilePath, bool trackAsUserDirectory)
        {
            if (string.IsNullOrWhiteSpace(jsonFilePath) || !File.Exists(jsonFilePath))
            {
                return 0;
            }

            var parsed = TryDeserializeProfilesDocument(jsonFilePath);
            int count = 0;

            for (int i = 0; i < parsed.StreamProfiles.Count; i++)
            {
                RegisterProfileInternal(parsed.StreamProfiles[i], trackAsUserDirectory);
                count++;
            }

            for (int i = 0; i < parsed.ChunkedVfsProfiles.Count; i++)
            {
                var vfs = parsed.ChunkedVfsProfiles[i];
                if (!vfs.Validate(out string? error))
                {
                    Logger.Warning($"Skipping invalid chunkedCatalogVfs profile '{vfs.ProfileId}' in '{Path.GetFileName(jsonFilePath)}': {error}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(vfs.ProfileId))
                {
                    vfs.ProfileId = $"chunked-vfs-{Guid.NewGuid():N}".Substring(0, 20);
                }

                ChunkedCatalogVfsRegistry.RegisterProfile(vfs);
                lock (providerLock)
                {
                    registeredChunkedVfsProfileIds.Add(vfs.ProfileId);
                    if (trackAsUserDirectory)
                    {
                        userDirChunkedVfsProfileIds.Add(vfs.ProfileId);
                    }
                    else
                    {
                        userDirChunkedVfsProfileIds.Remove(vfs.ProfileId);
                    }
                }
                count++;
            }

            for (int i = 0; i < parsed.ObfuscatedBundleProfiles.Count; i++)
            {
                var bundle = parsed.ObfuscatedBundleProfiles[i];
                if (!bundle.Validate(out string? error))
                {
                    Logger.Warning($"Skipping invalid obfuscatedBundleContainer profile '{bundle.Id}' in '{Path.GetFileName(jsonFilePath)}': {error}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(bundle.Id))
                {
                    bundle.Id = $"obfuscated-bundle-{Guid.NewGuid():N}".Substring(0, 26);
                }

                ObfuscatedBundleRegistry.RegisterProfile(bundle);
                lock (providerLock)
                {
                    registeredObfuscatedBundleProfileIds.Add(bundle.Id);
                    if (trackAsUserDirectory)
                    {
                        userDirObfuscatedBundleProfileIds.Add(bundle.Id);
                    }
                    else
                    {
                        userDirObfuscatedBundleProfileIds.Remove(bundle.Id);
                    }
                }
                count++;
            }

            if (count > 0 || parsed.HasMiddlewareSections)
            {
                try
                {
                    string fullPath = Path.GetFullPath(jsonFilePath);
                    lock (providerLock)
                    {
                        if (loadedProfileFilePathSet.Add(fullPath))
                        {
                            loadedProfileFilePaths.Add(fullPath);
                        }

                        if (trackAsUserDirectory)
                        {
                            userDirLoadedProfileFilePaths.Add(fullPath);
                        }
                        else
                        {
                            userDirLoadedProfileFilePaths.Remove(fullPath);
                        }
                    }
                }
                catch
                {
                }
            }

            return count;
        }

        public static int ImportProfilesFromFile(string jsonFilePath, bool saveToUserDirectory = true, string? userDirectory = null)
        {
            if (string.IsNullOrWhiteSpace(jsonFilePath) || !File.Exists(jsonFilePath))
            {
                return 0;
            }

            var items = TryDeserializeProfilesFile(jsonFilePath);
            for (int i = 0; i < items.Count; i++)
            {
                if (saveToUserDirectory)
                {
                    SaveProfileToUserDirectory(items[i], userDirectory);
                }
                else
                {
                    RegisterProfile(items[i]);
                }
            }
            return items.Count;
        }

        private readonly record struct ParsedProfilesDocument(
            List<DecryptionProfile> StreamProfiles,
            List<ChunkedCatalogVfsProfile> ChunkedVfsProfiles,
            List<ObfuscatedBundleProfile> ObfuscatedBundleProfiles,
            bool HasMiddlewareSections);

        private static List<DecryptionProfile> TryDeserializeProfilesFile(string jsonFilePath)
            => TryDeserializeProfilesDocument(jsonFilePath).StreamProfiles;

        private static ParsedProfilesDocument TryDeserializeProfilesDocument(string jsonFilePath)
        {
            var streamProfiles = new List<DecryptionProfile>();
            var chunkedVfsProfiles = new List<ChunkedCatalogVfsProfile>();
            var obfuscatedBundleProfiles = new List<ObfuscatedBundleProfile>();
            bool hasMiddlewareSections = false;

            try
            {
                string text = File.ReadAllText(jsonFilePath);
                string trimmed = text.TrimStart();
                if (trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    var list = JsonSerializer.Deserialize<List<DecryptionProfile>>(text, ProfileJsonOptions);
                    if (list != null)
                    {
                        streamProfiles.AddRange(list.Where(static p => p != null));
                    }
                }
                else if (trimmed.StartsWith("{", StringComparison.Ordinal))
                {
                    using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });

                    var root = doc.RootElement;
                    string? rootId = TryGetStringPropertyIgnoreCase(root, "id");
                    bool rootDisabled = TryGetBoolPropertyIgnoreCase(root, "enabled", out bool rootEnabled) && !rootEnabled;
                    bool hasContainerOrCollectionSection = false;

                    if (TryGetPropertyIgnoreCase(root, "profiles", out var profilesElem)
                        && profilesElem.ValueKind == JsonValueKind.Array)
                    {
                        hasContainerOrCollectionSection = true;
                        var list = JsonSerializer.Deserialize<List<DecryptionProfile>>(profilesElem.GetRawText(), ProfileJsonOptions);
                        if (list != null)
                        {
                            streamProfiles.AddRange(list.Where(static p => p != null));
                        }
                    }

                    if (TryGetPropertyIgnoreCase(root, "chunkedCatalogVfs", out var vfsElem))
                    {
                        hasContainerOrCollectionSection = true;
                        ParseChunkedVfsSection(vfsElem, rootId, rootDisabled, chunkedVfsProfiles);
                    }

                    if (TryGetPropertyIgnoreCase(root, "obfuscatedBundleContainers", out var bundlesElem))
                    {
                        hasContainerOrCollectionSection = true;
                        ParseObfuscatedBundleSection(bundlesElem, rootId, rootDisabled, obfuscatedBundleProfiles);
                    }

                    if (TryGetPropertyIgnoreCase(root, "obfuscatedBundleContainer", out var singleBundleElem))
                    {
                        hasContainerOrCollectionSection = true;
                        ParseObfuscatedBundleSection(singleBundleElem, rootId, rootDisabled, obfuscatedBundleProfiles);
                    }

                    if (TryGetPropertyIgnoreCase(root, "seededFnvXorProfiles", out _)
                        || TryGetPropertyIgnoreCase(root, "wwisePckKeys", out _)
                        || TryGetPropertyIgnoreCase(root, "xxteaTextProfiles", out _)
                        || TryGetPropertyIgnoreCase(root, "xxteaKeys", out _)
                        || TryGetPropertyIgnoreCase(root, "criwareHcaKeys", out _)
                        || TryGetPropertyIgnoreCase(root, "fmodFsbKeys", out _))
                    {
                        hasMiddlewareSections = true;
                        hasContainerOrCollectionSection = true;
                    }

                    bool isExternalVariantDocument = TryGetPropertyIgnoreCase(root, "schemaVersion", out _)
                        && (TryGetPropertyIgnoreCase(root, "streamTransform", out _)
                            || TryGetPropertyIgnoreCase(root, "chunkedCatalogVfs", out _)
                            || TryGetPropertyIgnoreCase(root, "obfuscatedBundleContainer", out _));

                    if (!hasContainerOrCollectionSection && !isExternalVariantDocument)
                    {
                        var single = JsonSerializer.Deserialize<DecryptionProfile>(text, ProfileJsonOptions);
                        if (single != null)
                        {
                            streamProfiles.Add(single);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to parse decryption profile file '{Path.GetFileName(jsonFilePath)}': {ex.Message}");
            }

            return new ParsedProfilesDocument(
                streamProfiles,
                chunkedVfsProfiles,
                obfuscatedBundleProfiles,
                hasMiddlewareSections);
        }

        private static void ParseChunkedVfsSection(
            JsonElement element,
            string? fallbackId,
            bool forceDisabled,
            List<ChunkedCatalogVfsProfile> destination)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<ChunkedCatalogVfsProfile>>(element.GetRawText(), ProfileJsonOptions);
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var item = list[i];
                        if (item == null) continue;
                        if (forceDisabled) item.Enabled = false;
                        destination.Add(item);
                    }
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                var single = JsonSerializer.Deserialize<ChunkedCatalogVfsProfile>(element.GetRawText(), ProfileJsonOptions);
                if (single != null)
                {
                    if (string.IsNullOrWhiteSpace(single.ProfileId) && !string.IsNullOrWhiteSpace(fallbackId))
                    {
                        single.ProfileId = fallbackId;
                    }
                    if (forceDisabled) single.Enabled = false;
                    destination.Add(single);
                }
            }
        }

        private static void ParseObfuscatedBundleSection(
            JsonElement element,
            string? fallbackId,
            bool forceDisabled,
            List<ObfuscatedBundleProfile> destination)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<ObfuscatedBundleProfile>>(element.GetRawText(), ProfileJsonOptions);
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var item = list[i];
                        if (item == null) continue;
                        if (forceDisabled) item.Enabled = false;
                        destination.Add(item);
                    }
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                var single = JsonSerializer.Deserialize<ObfuscatedBundleProfile>(element.GetRawText(), ProfileJsonOptions);
                if (single != null)
                {
                    if (string.IsNullOrWhiteSpace(single.Id) && !string.IsNullOrWhiteSpace(fallbackId))
                    {
                        single.Id = fallbackId;
                    }
                    if (forceDisabled) single.Enabled = false;
                    destination.Add(single);
                }
            }
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.ValueKind == JsonValueKind.Object)
            {
                if (obj.TryGetProperty(name, out value))
                {
                    return true;
                }

                foreach (var prop in obj.EnumerateObject())
                {
                    if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = prop.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        private static string? TryGetStringPropertyIgnoreCase(JsonElement obj, string name)
        {
            return TryGetPropertyIgnoreCase(obj, name, out var elem) && elem.ValueKind == JsonValueKind.String
                ? elem.GetString()
                : null;
        }

        private static bool TryGetBoolPropertyIgnoreCase(JsonElement obj, string name, out bool result)
        {
            if (TryGetPropertyIgnoreCase(obj, name, out var elem)
                && (elem.ValueKind == JsonValueKind.True || elem.ValueKind == JsonValueKind.False))
            {
                result = elem.GetBoolean();
                return true;
            }

            result = false;
            return false;
        }

        public static int LoadProfilesFromDirectory(string directoryPath)
            => LoadProfilesFromDirectoryInternal(directoryPath, trackAsUserDirectory: false);

        private static int LoadProfilesFromDirectoryInternal(string directoryPath, bool trackAsUserDirectory)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            {
                return 0;
            }

            int loaded = 0;
            foreach (var jsonFile in Directory.EnumerateFiles(directoryPath, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
            {
                loaded += LoadProfilesFromFileInternal(jsonFile, trackAsUserDirectory);
            }

            return loaded;
        }

        public static int LoadPluginsFromDirectory(string directoryPath)
            => LoadPluginsFromDirectoryInternal(directoryPath, trackAsUserDirectory: false);

        private static int LoadPluginsFromDirectoryInternal(string directoryPath, bool trackAsUserDirectory)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            {
                return 0;
            }

            int loadedProviders = 0;
            foreach (var dllPath in Directory.EnumerateFiles(directoryPath, "*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
            {
                loadedProviders += LoadDecryptionPluginInternal(dllPath, trackAsUserDirectory);
            }

            return loadedProviders;
        }

        public static int LoadDecryptionPlugin(string dllPath)
            => LoadDecryptionPluginInternal(dllPath, trackAsUserDirectory: false);

        private static int LoadDecryptionPluginInternal(string dllPath, bool trackAsUserDirectory)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            {
                return 0;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(dllPath);
            }
            catch
            {
                return 0;
            }

            UnloadDecryptionPlugin(fullPath);
            return LoadSingleDecryptionPlugin(fullPath, trackAsUserDirectory);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int LoadSingleDecryptionPlugin(string fullPath, bool trackAsUserDirectory)
        {
            long startGeneration;
            lock (providerLock)
            {
                startGeneration = pluginGeneration;
            }

            DecryptionPluginLoadContext? loadContext = null;
            var record = new LoadedDecryptionPluginRecord(fullPath);
            int loadedProviders = 0;
            bool committed = false;

            try
            {
                loadContext = new DecryptionPluginLoadContext(fullPath);
                byte[] assemblyBytes = File.ReadAllBytes(fullPath);
                Assembly assembly;
                using (var stream = new MemoryStream(assemblyBytes, writable: false))
                {
                    assembly = loadContext.LoadFromStream(stream);
                }

                Type[] exportedTypes;
                try
                {
                    exportedTypes = assembly.GetExportedTypes();
                }
                catch (ReflectionTypeLoadException rtle)
                {
                    exportedTypes = rtle.Types.Where(static t => t != null).Cast<Type>().ToArray();
                }

                foreach (var type in exportedTypes)
                {
                    if (type.IsAbstract || type.IsInterface)
                    {
                        continue;
                    }

                    bool isProvider = typeof(IStreamTransformProvider).IsAssignableFrom(type);
                    bool isVariantAdapter = typeof(IGameVariantAdapter).IsAssignableFrom(type);
                    if (!isProvider && !isVariantAdapter)
                    {
                        continue;
                    }

                    var ctor = type.GetConstructor(Type.EmptyTypes);
                    if (ctor == null)
                    {
                        continue;
                    }

                    var instance = Activator.CreateInstance(type);
                    if (instance == null)
                    {
                        continue;
                    }

                    if (isProvider && instance is IStreamTransformProvider provider)
                    {
                        RegisterProvider(provider);
                        record.Providers.Add(provider);
                        if (instance is IDisposable disposableProvider)
                        {
                            record.Disposables.Add(disposableProvider);
                        }
                        loadedProviders++;
                    }
                    else if (isVariantAdapter && instance is IGameVariantAdapter variantAdapter)
                    {
                        RegisterVariantAdapter(variantAdapter);
                        lock (providerLock)
                        {
                            pluginLoadedVariantAdapterIds.Add(variantAdapter.Id);
                        }
                        record.VariantAdapters.Add(variantAdapter);
                        if (instance is IDisposable disposableAdapter)
                        {
                            record.Disposables.Add(disposableAdapter);
                        }
                        loadedProviders++;
                    }
                }

                if (loadedProviders == 0)
                {
                    loadContext.Unload();
                    return 0;
                }

                record.AttachContext(loadContext);
                LoadedDecryptionPluginRecord? displaced = null;
                bool supersededByReset;
                lock (providerLock)
                {
                    supersededByReset = pluginGeneration != startGeneration;
                    if (supersededByReset)
                    {
                        RemoveRecordRegistrationsLocked(record);
                        Volatile.Write(ref activePipeline, BuildDefaultPipeline());
                    }
                    else
                    {
                        if (loadedPluginRecords.TryGetValue(fullPath, out displaced))
                        {
                            RemoveRecordRegistrationsLocked(displaced);
                            Volatile.Write(ref activePipeline, BuildDefaultPipeline());
                        }

                        loadedPluginRecords[fullPath] = record;
                        loadedPluginAssemblies.Add(fullPath);
                        if (trackAsUserDirectory)
                        {
                            userDirLoadedPluginPaths.Add(fullPath);
                        }
                        else
                        {
                            userDirLoadedPluginPaths.Remove(fullPath);
                        }
                    }
                }

                committed = true;

                if (displaced != null)
                {
                    UnloadPluginRecord(displaced);
                }

                if (supersededByReset)
                {
                    UnloadPluginRecord(record);
                    return 0;
                }

                return loadedProviders;
            }
            catch (Exception ex)
            {
                if (!committed)
                {
                    lock (providerLock)
                    {
                        RemoveRecordRegistrationsLocked(record);
                        Volatile.Write(ref activePipeline, BuildDefaultPipeline());
                    }

                    bool contextWasAttached = record.LoadContext != null;
                    UnloadPluginRecord(record);
                    if (!contextWasAttached && loadContext != null)
                    {
                        try
                        {
                            loadContext.Unload();
                        }
                        catch
                        {
                        }
                    }
                }

                Logger.Warning($"Failed to load decryption plugin '{Path.GetFileName(fullPath)}': {ex.Message}");
                return 0;
            }
        }

        public static bool UnloadDecryptionPlugin(string assemblyPath)
        {
            if (string.IsNullOrWhiteSpace(assemblyPath))
            {
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(assemblyPath);
            }
            catch
            {
                fullPath = assemblyPath;
            }

            LoadedDecryptionPluginRecord? record;
            lock (providerLock)
            {
                if (!loadedPluginRecords.Remove(fullPath, out record))
                {
                    return false;
                }

                RemoveRecordRegistrationsLocked(record);
                loadedPluginAssemblies.Remove(fullPath);
                userDirLoadedPluginPaths.Remove(fullPath);
                Volatile.Write(ref activePipeline, BuildDefaultPipeline());
            }

            UnloadPluginRecord(record);
            return true;
        }

        public static void UnloadLoadedDecryptionPlugins()
        {
            LoadedDecryptionPluginRecord[] recordsToUnload;
            lock (providerLock)
            {
                pluginGeneration++;
                userDirLoadedPluginPaths.Clear();
                if (loadedPluginRecords.Count == 0)
                {
                    return;
                }

                recordsToUnload = loadedPluginRecords.Values.ToArray();
                loadedPluginRecords.Clear();
                for (int i = 0; i < recordsToUnload.Length; i++)
                {
                    RemoveRecordRegistrationsLocked(recordsToUnload[i]);
                    loadedPluginAssemblies.Remove(recordsToUnload[i].AssemblyPath);
                }

                Volatile.Write(ref activePipeline, BuildDefaultPipeline());
            }

            for (int i = 0; i < recordsToUnload.Length; i++)
            {
                UnloadPluginRecord(recordsToUnload[i]);
            }
        }

        private static void RemoveRecordRegistrationsLocked(LoadedDecryptionPluginRecord record)
        {
            for (int i = 0; i < record.Providers.Count; i++)
            {
                IStreamTransformProvider provider = record.Providers[i];
                customProviders.RemoveAll(p => ReferenceEquals(p, provider));
            }

            for (int i = 0; i < record.VariantAdapters.Count; i++)
            {
                IGameVariantAdapter adapter = record.VariantAdapters[i];
                if (variantAdapterRegistryLazy.IsValueCreated
                    && variantAdapterRegistryLazy.Value.TryGetById(adapter.Id, out IGameVariantAdapter? current)
                    && ReferenceEquals(current, adapter))
                {
                    variantAdapterRegistryLazy.Value.Unregister(adapter.Id);
                    pluginLoadedVariantAdapterIds.Remove(adapter.Id);
                    if (string.Equals(selectedVariantAdapterId, adapter.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedVariantAdapterId = null;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnloadPluginRecord(LoadedDecryptionPluginRecord record)
        {
            for (int i = 0; i < record.Disposables.Count; i++)
            {
                try
                {
                    record.Disposables[i].Dispose();
                }
                catch
                {
                }
            }

            record.Disposables.Clear();
            record.Providers.Clear();
            record.VariantAdapters.Clear();

            DecryptionPluginLoadContext? alc = record.DetachContext();
            if (alc != null)
            {
                try
                {
                    alc.Unload();
                }
                catch
                {
                }
            }
        }

        private static string NormalizeProjectRootKey(string? projectRoot)
        {
            if (string.IsNullOrWhiteSpace(projectRoot))
            {
                return string.Empty;
            }

            string trimmed = projectRoot.Trim();
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            }
            catch
            {
                return Path.TrimEndingDirectorySeparator(trimmed);
            }
        }

        private static void EvictUserDirectoryProfilesAndPluginsLocked()
        {
            string[]? vfsIdsToRemove = null;
            string[]? bundleIdsToRemove = null;
            List<LoadedDecryptionPluginRecord>? recordsToUnload = null;

            lock (providerLock)
            {
                if (userDirStreamProfileIds.Count > 0)
                {
                    int removed = registeredProfiles.RemoveAll(p => userDirStreamProfileIds.Contains(p.Id));
                    userDirStreamProfileIds.Clear();
                    if (removed > 0)
                    {
                        Volatile.Write(ref activeProfilesSnapshot, registeredProfiles.Count == 0
                            ? Array.Empty<DecryptionProfile>()
                            : registeredProfiles.ToArray());
                    }
                }

                if (userDirChunkedVfsProfileIds.Count > 0)
                {
                    vfsIdsToRemove = userDirChunkedVfsProfileIds.ToArray();
                    for (int i = 0; i < vfsIdsToRemove.Length; i++)
                    {
                        registeredChunkedVfsProfileIds.Remove(vfsIdsToRemove[i]);
                    }
                    userDirChunkedVfsProfileIds.Clear();
                }

                if (userDirObfuscatedBundleProfileIds.Count > 0)
                {
                    bundleIdsToRemove = userDirObfuscatedBundleProfileIds.ToArray();
                    for (int i = 0; i < bundleIdsToRemove.Length; i++)
                    {
                        registeredObfuscatedBundleProfileIds.Remove(bundleIdsToRemove[i]);
                    }
                    userDirObfuscatedBundleProfileIds.Clear();
                }

                if (userDirLoadedProfileFilePaths.Count > 0)
                {
                    foreach (string filePath in userDirLoadedProfileFilePaths)
                    {
                        loadedProfileFilePathSet.Remove(filePath);
                    }
                    loadedProfileFilePaths.RemoveAll(p => userDirLoadedProfileFilePaths.Contains(p));
                    userDirLoadedProfileFilePaths.Clear();
                }

                if (userDirLoadedPluginPaths.Count > 0)
                {
                    foreach (string pluginPath in userDirLoadedPluginPaths)
                    {
                        if (loadedPluginRecords.Remove(pluginPath, out LoadedDecryptionPluginRecord? record))
                        {
                            RemoveRecordRegistrationsLocked(record);
                            loadedPluginAssemblies.Remove(pluginPath);
                            recordsToUnload ??= new List<LoadedDecryptionPluginRecord>();
                            recordsToUnload.Add(record);
                        }
                    }
                    userDirLoadedPluginPaths.Clear();

                    if (recordsToUnload is { Count: > 0 })
                    {
                        Volatile.Write(ref activePipeline, BuildDefaultPipeline());
                    }
                }
            }

            if (recordsToUnload != null)
            {
                for (int i = 0; i < recordsToUnload.Count; i++)
                {
                    UnloadPluginRecord(recordsToUnload[i]);
                }
            }

            if (vfsIdsToRemove != null || bundleIdsToRemove != null)
            {
                UnregisterLoadedContainerProfiles(
                    vfsIdsToRemove ?? Array.Empty<string>(),
                    bundleIdsToRemove ?? Array.Empty<string>());
            }
        }

        public static void EnsureLocalProfilesAndPluginsLoaded(string? projectRoot = null)
        {
            string rootKey = NormalizeProjectRootKey(projectRoot);
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            lock (localLoadLock)
            {
                string userDataDir = GetUserDataDirectory();
                string userDataKey = NormalizeProjectRootKey(userDataDir);

                if (!baseLocalProfilesLoaded)
                {
                    string appBase = AppContext.BaseDirectory;
                    LoadProfilesFromFile(Path.Combine(appBase, "decryption_profiles.json"));
                    LoadProfilesFromDirectory(Path.Combine(appBase, "DecryptionProfiles"));
                    LoadPluginsFromDirectory(GetAppDecryptionPluginsDirectory());
                    baseLocalProfilesLoaded = true;
                    loadedLocalRoots.Add(string.Empty);
                }

                if (!string.Equals(loadedUserDataDirectory, userDataKey, pathComparison))
                {
                    if (loadedUserDataDirectory != null)
                    {
                        EvictUserDirectoryProfilesAndPluginsLocked();
                    }

                    LoadProfilesFromDirectoryInternal(GetUserDecryptionProfilesDirectory(userDataDir), trackAsUserDirectory: true);
                    LoadProfilesFromDirectoryInternal(GetUserVariantProfilesDirectory(userDataDir), trackAsUserDirectory: true);
                    LoadPluginsFromDirectoryInternal(GetUserDecryptionPluginsDirectory(userDataDir), trackAsUserDirectory: true);
                    loadedUserDataDirectory = userDataKey;
                }

                if (rootKey.Length > 0 && !loadedLocalRoots.Contains(rootKey) && Directory.Exists(rootKey))
                {
                    LoadProfilesFromFile(Path.Combine(rootKey, "decryption_profiles.json"));
                    loadedLocalRoots.Add(rootKey);
                }
            }
        }

        public static (int ProfilesLoaded, int PluginsLoaded) LoadLocalProfilesAndPlugins(string? projectRoot = null)
        {
            string rootKey = NormalizeProjectRootKey(projectRoot);
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            lock (localLoadLock)
            {
                int profiles = 0;
                int plugins = 0;

                string appBase = AppContext.BaseDirectory;
                string userDataDir = GetUserDataDirectory();
                string userDataKey = NormalizeProjectRootKey(userDataDir);

                if (loadedUserDataDirectory != null && !string.Equals(loadedUserDataDirectory, userDataKey, pathComparison))
                {
                    EvictUserDirectoryProfilesAndPluginsLocked();
                }

                profiles += LoadProfilesFromFile(Path.Combine(appBase, "decryption_profiles.json"));
                profiles += LoadProfilesFromDirectory(Path.Combine(appBase, "DecryptionProfiles"));
                profiles += LoadProfilesFromDirectoryInternal(GetUserDecryptionProfilesDirectory(userDataDir), trackAsUserDirectory: true);
                profiles += LoadProfilesFromDirectoryInternal(GetUserVariantProfilesDirectory(userDataDir), trackAsUserDirectory: true);

                if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
                {
                    profiles += LoadProfilesFromFile(Path.Combine(projectRoot, "decryption_profiles.json"));
                }

                plugins += LoadPluginsFromDirectory(GetAppDecryptionPluginsDirectory());
                plugins += LoadPluginsFromDirectoryInternal(GetUserDecryptionPluginsDirectory(userDataDir), trackAsUserDirectory: true);

                baseLocalProfilesLoaded = true;
                loadedUserDataDirectory = userDataKey;
                loadedLocalRoots.Add(string.Empty);
                if (rootKey.Length > 0)
                {
                    loadedLocalRoots.Add(rootKey);
                }

                return (profiles, plugins);
            }
        }

        public static (int ProfilesLoaded, int PluginsLoaded) ReloadLocalProfilesAndPlugins(string? projectRoot = null)
        {
            lock (localLoadLock)
            {
                baseLocalProfilesLoaded = false;
                loadedUserDataDirectory = null;
                loadedLocalRoots.Clear();

                string[] vfsIdsToRemove;
                string[] bundleIdsToRemove;
                LoadedDecryptionPluginRecord[] recordsToUnload;
                lock (providerLock)
                {
                    pluginGeneration++;
                    registeredProfiles.Clear();
                    userDirStreamProfileIds.Clear();
                    Volatile.Write(ref activeProfilesSnapshot, Array.Empty<DecryptionProfile>());
                    vfsIdsToRemove = registeredChunkedVfsProfileIds.ToArray();
                    registeredChunkedVfsProfileIds.Clear();
                    userDirChunkedVfsProfileIds.Clear();
                    bundleIdsToRemove = registeredObfuscatedBundleProfileIds.ToArray();
                    registeredObfuscatedBundleProfileIds.Clear();
                    userDirObfuscatedBundleProfileIds.Clear();
                    loadedProfileFilePaths.Clear();
                    loadedProfileFilePathSet.Clear();
                    userDirLoadedProfileFilePaths.Clear();
                    recordsToUnload = loadedPluginRecords.Values.ToArray();
                    loadedPluginRecords.Clear();
                    userDirLoadedPluginPaths.Clear();
                    customProviders.Clear();
                    if (variantAdapterRegistryLazy.IsValueCreated)
                    {
                        foreach (var adapterId in pluginLoadedVariantAdapterIds)
                        {
                            variantAdapterRegistryLazy.Value.Unregister(adapterId);
                            if (string.Equals(selectedVariantAdapterId, adapterId, StringComparison.OrdinalIgnoreCase))
                            {
                                selectedVariantAdapterId = null;
                            }
                        }
                    }
                    pluginLoadedVariantAdapterIds.Clear();
                    loadedPluginAssemblies.Clear();
                    Volatile.Write(ref activePipeline, null);
                }

                for (int i = 0; i < recordsToUnload.Length; i++)
                {
                    UnloadPluginRecord(recordsToUnload[i]);
                }

                UnregisterLoadedContainerProfiles(vfsIdsToRemove, bundleIdsToRemove);
                return LoadLocalProfilesAndPlugins(projectRoot);
            }
        }

        private static void UnregisterLoadedContainerProfiles(string[] vfsIds, string[] bundleIds)
        {
            for (int i = 0; i < vfsIds.Length; i++)
            {
                ChunkedCatalogVfsRegistry.UnregisterProfile(vfsIds[i]);
            }

            for (int i = 0; i < bundleIds.Length; i++)
            {
                ObfuscatedBundleRegistry.UnregisterProfile(bundleIds[i]);
            }
        }

        private sealed class LoadedDecryptionPluginRecord
        {
            public string AssemblyPath { get; }
            public DecryptionPluginLoadContext? LoadContext { get; private set; }
            public List<IStreamTransformProvider> Providers { get; } = new();
            public List<IGameVariantAdapter> VariantAdapters { get; } = new();
            public List<IDisposable> Disposables { get; } = new();

            public LoadedDecryptionPluginRecord(string assemblyPath)
            {
                AssemblyPath = assemblyPath;
            }

            public void AttachContext(DecryptionPluginLoadContext context)
            {
                LoadContext = context;
            }

            public DecryptionPluginLoadContext? DetachContext()
            {
                DecryptionPluginLoadContext? context = LoadContext;
                LoadContext = null;
                return context;
            }
        }

        private sealed class DecryptionPluginLoadContext : AssemblyLoadContext
        {
            private readonly AssemblyDependencyResolver resolver;

            public DecryptionPluginLoadContext(string pluginPath)
                : base(isCollectible: true)
            {
                resolver = new AssemblyDependencyResolver(pluginPath);
            }

            protected override Assembly? Load(AssemblyName assemblyName)
            {
                if (string.Equals(assemblyName.Name, typeof(IStreamTransformProvider).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                {
                    return typeof(IStreamTransformProvider).Assembly;
                }

                string? path = resolver.ResolveAssemblyToPath(assemblyName);
                if (path == null || !File.Exists(path))
                {
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(path);
                using var stream = new MemoryStream(bytes, writable: false);
                return LoadFromStream(stream);
            }
        }

        private static IReadOnlyList<DecryptionProfile> GetProfilesSnapshot()
            => Volatile.Read(ref activeProfilesSnapshot);

        /// <summary>
        /// Clears per-project Addressables catalog decryption caches without removing user-configured
        /// decryption profiles or local transform plugins.
        /// </summary>
        public static void ClearSessionCaches()
        {
            lock (catalogLock)
            {
                loadedCatalogs.Clear();
                metadataMap.Clear();
            }

            PassphraseCtrTransformProvider.ClearCache();
            CompositeStringKeyTransformProvider.ClearCache();
            AddressablesCatalogDependencyResolver.ClearCache();
        }

        /// <summary>
        /// Forgets all parsed Addressables catalogs and custom profiles/providers so they are re-read.
        /// </summary>
        public static void Clear()
        {
            ClearSessionCaches();

            string[] vfsIdsToRemove;
            string[] bundleIdsToRemove;
            LoadedDecryptionPluginRecord[] recordsToUnload;
            lock (localLoadLock)
            {
                baseLocalProfilesLoaded = false;
                loadedUserDataDirectory = null;
                loadedLocalRoots.Clear();

                lock (providerLock)
                {
                    pluginGeneration++;
                    registeredProfiles.Clear();
                    userDirStreamProfileIds.Clear();
                    Volatile.Write(ref activeProfilesSnapshot, Array.Empty<DecryptionProfile>());
                    vfsIdsToRemove = registeredChunkedVfsProfileIds.ToArray();
                    registeredChunkedVfsProfileIds.Clear();
                    userDirChunkedVfsProfileIds.Clear();
                    bundleIdsToRemove = registeredObfuscatedBundleProfileIds.ToArray();
                    registeredObfuscatedBundleProfileIds.Clear();
                    userDirObfuscatedBundleProfileIds.Clear();
                    loadedProfileFilePaths.Clear();
                    loadedProfileFilePathSet.Clear();
                    userDirLoadedProfileFilePaths.Clear();
                    recordsToUnload = loadedPluginRecords.Values.ToArray();
                    loadedPluginRecords.Clear();
                    userDirLoadedPluginPaths.Clear();
                    customProviders.Clear();
                    if (variantAdapterRegistryLazy.IsValueCreated)
                    {
                        foreach (var adapterId in pluginLoadedVariantAdapterIds)
                        {
                            variantAdapterRegistryLazy.Value.Unregister(adapterId);
                            if (string.Equals(selectedVariantAdapterId, adapterId, StringComparison.OrdinalIgnoreCase))
                            {
                                selectedVariantAdapterId = null;
                            }
                        }
                    }
                    pluginLoadedVariantAdapterIds.Clear();
                    loadedPluginAssemblies.Clear();
                    Volatile.Write(ref activePipeline, null);
                }
            }

            for (int i = 0; i < recordsToUnload.Length; i++)
            {
                UnloadPluginRecord(recordsToUnload[i]);
            }

            UnregisterLoadedContainerProfiles(vfsIdsToRemove, bundleIdsToRemove);
            ChunkedCatalogVfsRegistry.ClearCachedReaders();
        }

        public static Stream? CheckAndDecryptStream(Stream? stream, string? filePath)
            => CheckAndDecryptStream(stream, filePath, out _, out _);

        public static Stream? CheckAndDecryptStream(
            Stream? stream,
            string? filePath,
            out string? appliedProviderId,
            out StreamEncryptionBarrier? detectedBarrier)
        {
            appliedProviderId = null;
            detectedBarrier = null;

            if (stream == null || !stream.CanRead || !stream.CanSeek || string.IsNullOrEmpty(filePath))
            {
                return stream;
            }

            long startPos = stream.Position;
            long remaining = stream.Length - startPos;
            if (remaining < 26)
            {
                return stream;
            }

            int probeSize = (int)Math.Min(UnityHeaderProbe.DefaultProbeBufferSize, remaining);
            byte[] rentedProbe = ArrayPool<byte>.Shared.Rent(probeSize);
            try
            {
                int read = stream.Read(rentedProbe, 0, probeSize);
                if (stream.Position != startPos)
                {
                    stream.Position = startPos;
                }
                if (read < 26)
                {
                    return stream;
                }

                return CheckAndDecryptStream(
                    stream,
                    filePath,
                    rentedProbe.AsSpan(0, read),
                    startPos,
                    remaining,
                    out appliedProviderId,
                    out detectedBarrier);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedProbe);
            }
        }

        internal static Stream? CheckAndDecryptStream(
            Stream? stream,
            string? filePath,
            ReadOnlySpan<byte> headerSpan,
            long startPos,
            long remaining,
            out string? appliedProviderId,
            out StreamEncryptionBarrier? detectedBarrier)
        {
            appliedProviderId = null;
            detectedBarrier = null;

            if (stream == null || !stream.CanRead || !stream.CanSeek || string.IsNullOrEmpty(filePath))
            {
                return stream;
            }

            if (remaining < 26 || headerSpan.Length < 26)
            {
                return stream;
            }

            if (stream.Position != startPos)
            {
                stream.Position = startPos;
            }

            var providers = GetActivePipeline();
            for (int i = 0; i < providers.Length; i++)
            {
                var provider = providers[i];
                var transformed = provider.TryTransform(stream, filePath, headerSpan);
                if (transformed != null && !ReferenceEquals(transformed, stream))
                {
                    appliedProviderId = provider.Id;
                    return transformed;
                }
                if (stream.Position != startPos)
                {
                    stream.Position = startPos;
                }
            }

            if (UnityHeaderProbe.TryDetectEncryptionBarrier(headerSpan, remaining, filePath, out var barrier))
            {
                detectedBarrier = barrier;
            }

            return stream;
        }

        public static bool InspectFileBarrier(string filePath, out StreamEncryptionBarrier barrier)
        {
            barrier = default;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return false;
            }

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < 26)
                {
                    return false;
                }

                var resolved = CheckAndDecryptStream(fs, filePath, out var appliedProviderId, out var detectedBarrier);
                if (resolved != null && !ReferenceEquals(resolved, fs))
                {
                    resolved.Dispose();
                }

                if (!string.IsNullOrEmpty(appliedProviderId))
                {
                    return false;
                }

                if (detectedBarrier.HasValue)
                {
                    barrier = detectedBarrier.Value;
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryTestProfileOnFile(DecryptionProfile profile, string filePath, out string? unlockedHeaderSummary)
        {
            unlockedHeaderSummary = null;
            if (profile == null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return false;
            }

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < 20)
                {
                    return false;
                }

                return DeclarativeProfileTransformProvider.TryTestProfileOnStream(profile, fs, filePath, out unlockedHeaderSummary);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryFindMatchingProfile(
            string filePath,
            out DecryptionProfile? matchedProfile,
            out string? appliedProviderId)
        {
            matchedProfile = null;
            appliedProviderId = null;

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return false;
            }

            try
            {
                string? providerId;
                using (var probeFs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (probeFs.Length < 20)
                    {
                        return false;
                    }

                    Stream? resolved = CheckAndDecryptStream(probeFs, filePath, out providerId, out _);
                    if (resolved != null && !ReferenceEquals(resolved, probeFs))
                    {
                        resolved.Dispose();
                    }
                }

                appliedProviderId = providerId;
                if (string.IsNullOrEmpty(providerId))
                {
                    return false;
                }

                if (string.Equals(providerId, "Block512Catalog", StringComparison.OrdinalIgnoreCase))
                {
                    string? token = TryResolveBlock512Token(filePath);
                    if (string.IsNullOrWhiteSpace(token))
                    {
                        return false;
                    }

                    var synthesized = new DecryptionProfile
                    {
                        Id = "block512-catalog",
                        Description = "Synthesized from Block512 Addressables catalog",
                        Enabled = true,
                        Algorithm = "chacha-512b-xor",
                        Block512Token = token,
                        ValidateUnityHeader = true
                    };

                    if (TryTestProfileOnFile(synthesized, filePath, out _))
                    {
                        matchedProfile = synthesized;
                        return true;
                    }

                    return false;
                }

                if (!string.Equals(providerId, "DeclarativeProfile", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var profiles = GetProfilesSnapshot();
                if (profiles.Count == 0)
                {
                    return false;
                }

                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < 20)
                {
                    return false;
                }

                int probeSize = (int)Math.Min(UnityHeaderProbe.DefaultProbeBufferSize, fs.Length);
                byte[] headerBuffer = new byte[probeSize];
                int read = 0;
                while (read < probeSize)
                {
                    int n = fs.Read(headerBuffer, read, probeSize - read);
                    if (n <= 0) break;
                    read += n;
                }
                fs.Position = 0;

                ReadOnlySpan<byte> initialHeader = headerBuffer.AsSpan(0, read);
                bool alreadyPlaintextUnity = UnityHeaderProbe.TryParseUnityBundleHeader(initialHeader, 0, fs.Length, out _, out _, out _, out _)
                    || UnityHeaderProbe.IsSerializedFileHeader(initialHeader, fs.Length);

                string fileName = Path.GetFileName(filePath);
                string normalizedPath = filePath.Replace('\\', '/');

                for (int i = 0; i < profiles.Count; i++)
                {
                    var profile = profiles[i];
                    if (!profile.Enabled)
                    {
                        continue;
                    }

                    if (profile.ValidateUnityHeader && alreadyPlaintextUnity)
                    {
                        continue;
                    }

                    if (!MatchesProfileCriteria(profile, fileName, normalizedPath, initialHeader, fs.Length))
                    {
                        continue;
                    }

                    fs.Position = 0;
                    if (DeclarativeProfileTransformProvider.TryTestProfileOnStream(profile, fs, filePath, out _))
                    {
                        matchedProfile = profile.Clone();
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool MatchesProfileCriteria(
            DecryptionProfile profile,
            string fileName,
            string normalizedPath,
            ReadOnlySpan<byte> initialHeader,
            long streamLength)
        {
            if (profile.SkipBytes < 0 || profile.SkipBytes >= streamLength)
            {
                return false;
            }

            if (profile.MinFileSize > 0 && streamLength < profile.MinFileSize)
            {
                return false;
            }

            if (profile.SizeMultiple > 1 && ((streamLength - profile.SkipBytes) % profile.SizeMultiple) != 0)
            {
                return false;
            }

            bool hasMatcher = profile.ValidateUnityHeader;

            if (!string.IsNullOrWhiteSpace(profile.FileNamePattern))
            {
                hasMatcher = true;
                if (!MatchesAnyWildcardPattern(fileName, profile.FileNamePattern!))
                {
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(profile.PathPattern))
            {
                hasMatcher = true;
                if (!MatchesAnyWildcardPattern(normalizedPath, profile.PathPattern!))
                {
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(profile.MagicHex))
            {
                hasMatcher = true;
                byte[]? magic = DeclarativeProfileTransformProvider.TryParseHexBytes(profile.MagicHex);
                if (magic == null || magic.Length == 0 || !UnityHeaderProbe.MatchesAt(initialHeader, profile.MagicOffset, magic))
                {
                    return false;
                }
            }

            return hasMatcher;
        }

        private static bool MatchesAnyWildcardPattern(string text, string patternList)
        {
            var parts = patternList.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                var p = parts[i].Trim();
                if (p.Length > 0 && FileSystemName.MatchesSimpleExpression(p, text, ignoreCase: true))
                {
                    return true;
                }
            }
            return false;
        }

        public static string? TryResolveBlock512Token(string? filePath, string? explicitCatalogPath = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return null;
            }

            string fileName = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(fileName))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(explicitCatalogPath))
            {
                string trimmedCatalog = explicitCatalogPath.Trim();
                if (File.Exists(trimmedCatalog))
                {
                    if (TryResolveTokenFromExplicitCatalog(trimmedCatalog, fileName, out var directToken))
                    {
                        return directToken;
                    }
                }
            }

            if (!metadataMap.TryGetValue(fileName, out var meta))
            {
                LocateAndParseCatalog(filePath);
                if (!metadataMap.TryGetValue(fileName, out meta))
                {
                    return null;
                }
            }

            return $"{meta.BundleName}_{meta.Hash}-{meta.Crc}";
        }

        public sealed class Block512CatalogTransformProvider : IStreamTransformProvider
        {
            public string Id => "Block512Catalog";
            public int Priority => 100;

            public Stream? TryTransform(Stream stream, string filePath, ReadOnlySpan<byte> initialHeader)
            {
                if (!UnityHeaderProbe.MatchesAt(initialHeader, 0, "Encryption"u8))
                {
                    return null;
                }

                string? token = TryResolveBlock512Token(filePath);
                if (string.IsNullOrEmpty(token))
                {
                    return null;
                }

                return new DecryptedStream(stream, token);
            }
        }

        private static bool TryResolveTokenFromExplicitCatalog(string catalogPath, string fileName, out string? token)
        {
            token = null;
            try
            {
                string fullCatalogPath = Path.GetFullPath(catalogPath);
                if (AddressablesCatalogDependencyResolver.TryLoadCatalog(fullCatalogPath, out var parsed) && parsed != null)
                {
                    if (parsed.ByFileName.TryGetValue(fileName, out var nodes))
                    {
                        for (int i = 0; i < nodes.Count; i++)
                        {
                            var node = nodes[i];
                            if (!string.IsNullOrEmpty(node.BundleName) && !string.IsNullOrEmpty(node.Hash))
                            {
                                string crc = string.IsNullOrEmpty(node.Crc) ? "0" : node.Crc;
                                token = $"{node.BundleName}_{node.Hash}-{crc}";
                                return true;
                            }
                        }
                    }

                    for (int i = 0; i < parsed.Bundles.Count; i++)
                    {
                        var node = parsed.Bundles[i];
                        if (string.Equals(node.BundleFileName, fileName, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrEmpty(node.BundleName)
                            && !string.IsNullOrEmpty(node.Hash))
                        {
                            string crc = string.IsNullOrEmpty(node.Crc) ? "0" : node.Crc;
                            token = $"{node.BundleName}_{node.Hash}-{crc}";
                            return true;
                        }
                    }
                }

                // Also parse into shared cache as JSON fallback
                ParseCatalog(fullCatalogPath);
                if (metadataMap.TryGetValue(fileName, out var meta))
                {
                    token = $"{meta.BundleName}_{meta.Hash}-{meta.Crc}";
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: catalogPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to read Addressables decryption token from catalog '{catalogPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            return false;
        }

        private static void LocateAndParseCatalog(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath))
                return;
            try
            {
                var catalogPaths = AddressablesCatalogDependencyResolver.FindCatalogPathsForFiles(new[] { filePath });

                // Also check application base directory only (never walk parent directories of app base)
                string appBase = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrEmpty(appBase) && Directory.Exists(appBase))
                {
                    AddTopLevelCatalogCandidates(appBase, catalogPaths);
                }

                for (int i = 0; i < catalogPaths.Count; i++)
                {
                    ParseCatalog(catalogPaths[i]);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: filePath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to locate Addressables catalog for '{filePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        private static void AddTopLevelCatalogCandidates(string directory, List<string> target)
        {
            void TryAdd(string path)
            {
                if (File.Exists(path) && !target.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    target.Add(path);
                }
            }

            TryAdd(Path.Combine(directory, "catalog.json"));
            TryAdd(Path.Combine(directory, "catalog.bin"));

            try
            {
                foreach (var candidate in Directory.EnumerateFiles(directory, "catalog*.json", SearchOption.TopDirectoryOnly))
                {
                    TryAdd(candidate);
                }

                foreach (var candidate in Directory.EnumerateFiles(directory, "catalog*.bin", SearchOption.TopDirectoryOnly))
                {
                    TryAdd(candidate);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: directory);
                Logger.Warning(
                    $"[{classified.Code}] Failed to enumerate Addressables catalog candidates in '{directory}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        private static void ParseCatalog(string catalogPath)
        {
            string fullPath = Path.GetFullPath(catalogPath);
            lock (catalogLock)
            {
                if (loadedCatalogs.Contains(fullPath))
                    return;

                try
                {
                    ParseCatalogCore(fullPath);
                }
                finally
                {
                    // Mark as loaded only after parsing finished (successfully or not) so that
                    // no thread can skip parsing while metadataMap is still being populated.
                    loadedCatalogs.Add(fullPath);
                }
            }
        }

        private static void ParseCatalogCore(string fullPath)
        {
            try
            {
                int addedFromResolver = AddressablesCatalogDependencyResolver.TryExtractBlock512BundleMetadata(
                    fullPath,
                    static (fileName, bundleName, hash, crc) => metadataMap[fileName] = (bundleName, hash, crc));

                if (addedFromResolver > 0 || string.Equals(Path.GetExtension(fullPath), ".bin", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                string content = File.ReadAllText(fullPath);

                string? entryDataString = null;
                var entryMatch = Regex.Match(content, @"""m_EntryDataString""\s*:\s*""([^""]+)""");
                if (entryMatch.Success)
                    entryDataString = entryMatch.Groups[1].Value;

                string? extraDataString = null;
                var extraMatch = Regex.Match(content, @"""m_ExtraDataString""\s*:\s*""([^""]+)""");
                if (extraMatch.Success)
                    extraDataString = extraMatch.Groups[1].Value;

                if (string.IsNullOrEmpty(entryDataString) || string.IsNullOrEmpty(extraDataString))
                    return;

                List<string> internalIds = new List<string>();
                var idsMatch = Regex.Match(content, @"""m_InternalIds""\s*:\s*\[([^\[\]]*)\]");
                if (idsMatch.Success)
                {
                    var idMatches = Regex.Matches(idsMatch.Groups[1].Value, @"""((?:[^""\\]|\\.)*)""");
                    foreach (Match m in idMatches)
                    {
                        internalIds.Add(m.Groups[1].Value);
                    }
                }

                List<string> prefixes = new List<string>();
                var prefMatch = Regex.Match(content, @"""m_InternalIdPrefixes""\s*:\s*\[([^\[\]]*)\]");
                if (prefMatch.Success)
                {
                    var prefMatches = Regex.Matches(prefMatch.Groups[1].Value, @"""((?:[^""\\]|\\.)*)""");
                    foreach (Match m in prefMatches)
                    {
                        prefixes.Add(m.Groups[1].Value);
                    }
                }

                byte[] entryBytes = Convert.FromBase64String(entryDataString);
                byte[] extraBytes = Convert.FromBase64String(extraDataString);

                if (entryBytes.Length < 4)
                    return;

                int entryCount = BitConverter.ToInt32(entryBytes, 0);
                for (int i = 0; i < entryCount; i++)
                {
                    int idx = 4 + i * 28;
                    if (idx + 28 > entryBytes.Length)
                        break;

                    int internalIdIdx = BitConverter.ToInt32(entryBytes, idx);
                    int dataIdx = BitConverter.ToInt32(entryBytes, idx + 16);

                    if (dataIdx >= 0 && internalIdIdx >= 0 && internalIdIdx < internalIds.Count)
                    {
                        string internalPath = ExpandId(internalIds[internalIdIdx], prefixes);
                        if (internalPath.Contains("Embed") || internalPath.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
                        {
                            string? json = ReadObject(extraBytes, dataIdx);
                            if (json != null)
                            {
                                var bundleNameMatch = Regex.Match(json, @"""m_BundleName""\s*:\s*""([^""]+)""");
                                var hashMatch = Regex.Match(json, @"""m_Hash""\s*:\s*""([^""]+)""");
                                var crcMatch = Regex.Match(json, @"""m_Crc""\s*:\s*(\d+)");

                                if (bundleNameMatch.Success && hashMatch.Success)
                                {
                                    string bundleName = bundleNameMatch.Groups[1].Value;
                                    string hash = hashMatch.Groups[1].Value;
                                    string crc = crcMatch.Success ? crcMatch.Groups[1].Value : "0";

                                    string fileName = Path.GetFileName(internalPath);
                                    if (!string.IsNullOrEmpty(fileName))
                                    {
                                        metadataMap[fileName] = (bundleName, hash, crc);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: fullPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to parse Addressables catalog '{fullPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        private static string ExpandId(string val, List<string> prefixes)
        {
            if (prefixes == null || prefixes.Count == 0)
                return val;

            int hashIdx = val.IndexOf('#');
            if (hashIdx == -1)
                return val;

            string numStr = val.Substring(0, hashIdx);
            string rest = val.Substring(hashIdx + 1);

            if (int.TryParse(numStr, out int idx) && idx >= 0 && idx < prefixes.Count)
            {
                return prefixes[idx] + rest;
            }

            return val;
        }

        private static string? ReadObject(byte[] data, int offset)
        {
            if (offset >= data.Length)
                return null;

            byte objType = data[offset];
            offset += 1;

            if (objType == 0) // AsciiString
            {
                if (offset + 4 > data.Length)
                    return null;
                int length = BitConverter.ToInt32(data, offset);
                offset += 4;
                if (offset + length > data.Length)
                    return null;
                return Encoding.ASCII.GetString(data, offset, length);
            }
            else if (objType == 1) // UnicodeString
            {
                if (offset + 4 > data.Length)
                    return null;
                int length = BitConverter.ToInt32(data, offset);
                offset += 4;
                if (offset + length > data.Length)
                    return null;
                return Encoding.Unicode.GetString(data, offset, length);
            }
            else if (objType == 7) // JsonObject
            {
                if (offset >= data.Length)
                    return null;
                byte assemblyLen = data[offset];
                offset += 1 + assemblyLen;

                if (offset >= data.Length)
                    return null;
                byte classLen = data[offset];
                offset += 1 + classLen;

                if (offset + 4 > data.Length)
                    return null;
                int jsonLen = BitConverter.ToInt32(data, offset);
                offset += 4;

                if (offset + jsonLen > data.Length)
                    return null;
                return Encoding.Unicode.GetString(data, offset, jsonLen);
            }

            return null;
        }
    }
}
