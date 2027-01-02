using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class CliAndCaptureIntegrationTests
    {
        private const string GameName = "Sample Game";
        private const string CacheDirectoryVariable = "ASSETSTUDIO_DECOMPRESSION_CACHE_DIR";
        private const string DisableCacheOption = "--no-decompression-cache";

        [Fact]
        public void Cli_ScanUsesUserProfilesByDefault_AndHonoursProfileOptions()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            var random = new Random(101);
            byte[] key = new byte[32];
            byte[] iv = new byte[16];
            random.NextBytes(key);
            random.NextBytes(iv);
            var profile = new DecryptionProfile
            {
                Id = "cli-local-test",
                Algorithm = "aes-cbc",
                KeyHex = Convert.ToHexString(key),
                IvHex = Convert.ToHexString(iv),
                Padding = "pkcs7",
                FileNamePattern = "*.enc",
                ValidateUnityHeader = true,
            };
            try
            {
                string input = Path.Combine(root, "input");
                Directory.CreateDirectory(input);
                byte[] plain = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-cli", 3000, 5);
                File.WriteAllBytes(Path.Combine(input, "pack.enc"), RuntimeGameCaptureTests.EncryptAes(plain, key, iv, Array.Empty<byte>(), CipherMode.CBC, true, false));

                string userDirectory = Path.Combine(root, "userdata");
                string profilesDirectory = Path.Combine(userDirectory, "DecryptionProfiles");
                Directory.CreateDirectory(profilesDirectory);
                string userFile = Path.Combine(profilesDirectory, profile.Id + ".json");
                File.WriteAllText(userFile, JsonSerializer.Serialize(profile));
                string externalFile = Path.Combine(root, "external.json");
                File.WriteAllText(externalFile, JsonSerializer.Serialize(profile));

                string? previous = Environment.GetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable);
                try
                {
                    Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, userDirectory);
                    Assert.Equal(profilesDirectory, DecryptionHelper.GetUserDecryptionProfilesDirectory());

                    (int exit, string stdout, _) = InvokeCli("scan", "--no-local-profiles", input);
                    Assert.Equal(0, exit);
                    Assert.Contains("Encrypted: 1", stdout, StringComparison.Ordinal);
                    Assert.DoesNotContain("[UnityFS", stdout, StringComparison.Ordinal);

                    (exit, stdout, _) = InvokeCli("scan", input);
                    Assert.Equal(0, exit);
                    Assert.Contains("Encrypted: 0", stdout, StringComparison.Ordinal);
                    Assert.Contains("[UnityFS", stdout, StringComparison.Ordinal);
                    DecryptionHelper.RemoveProfile(profile.Id);

                    (exit, stdout, _) = InvokeCli("scan", "--no-local-profiles", "--profiles", externalFile, input);
                    Assert.Equal(0, exit);
                    Assert.Contains("[UnityFS", stdout, StringComparison.Ordinal);
                    DecryptionHelper.RemoveProfile(profile.Id);

                    (exit, _, string stderr) = InvokeCli("scan", "--no-local-profiles", "--profiles", Path.Combine(root, "missing.json"), input);
                    Assert.Equal(CliRunner.ExitInvalidArguments, exit);
                    Assert.Contains("does not exist", stderr, StringComparison.Ordinal);

                    (exit, _, stderr) = InvokeCli("scan", "--profiles");
                    Assert.Equal(CliRunner.ExitInvalidArguments, exit);
                    Assert.Contains("missing value", stderr, StringComparison.Ordinal);

                    Assert.Contains("--no-local-profiles", InvokeCli("--help").StdOut, StringComparison.Ordinal);
                }
                finally
                {
                    Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, previous);
                }
            }
            finally
            {
                DecryptionHelper.RemoveProfile(profile.Id);
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void EnsureLocalProfilesAndPluginsLoaded_SwitchingUserDataDir_EvictsOldUserProfilesAndPreservesProgrammaticProfiles()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            string? previous = Environment.GetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable);
            DecryptionHelper.Clear();
            try
            {
                string dirA = Path.Combine(root, "userdata_a");
                string dirAProfiles = Path.Combine(dirA, "DecryptionProfiles");
                string dirAVariants = Path.Combine(dirA, "VariantProfiles");
                string dirAPlugins = Path.Combine(dirA, "Plugins", "Decryption");
                string dirB = Path.Combine(root, "userdata_b_empty");
                string dirC = Path.Combine(root, "userdata_c");
                string dirCProfiles = Path.Combine(dirC, "DecryptionProfiles");
                Directory.CreateDirectory(dirAProfiles);
                Directory.CreateDirectory(dirAVariants);
                Directory.CreateDirectory(dirAPlugins);
                Directory.CreateDirectory(dirB);
                Directory.CreateDirectory(dirCProfiles);

                string pluginAssemblyName = "UserDirSwitchPlugin_" + Guid.NewGuid().ToString("N")[..8];
                string pluginPathA = Path.Combine(dirAPlugins, pluginAssemblyName + ".dll");
                EmitSyntheticDecryptionPluginDll(pluginPathA, pluginAssemblyName);
                var programmaticProvider = new NoOpStreamTransformProvider("programmatic-provider-preserved");

                var userProfileA = new DecryptionProfile
                {
                    Id = "user-dir-a-stream",
                    Algorithm = "xor",
                    KeyHex = "AA",
                    FileNamePattern = "*.enc",
                    ValidateUnityHeader = true,
                };
                var overriddenProfileFromA = new DecryptionProfile
                {
                    Id = "user-dir-a-override",
                    Description = "from-dir-a",
                    Algorithm = "xor",
                    KeyHex = "BB",
                    FileNamePattern = "*.enc",
                    ValidateUnityHeader = true,
                };
                var programmaticProfile = new DecryptionProfile
                {
                    Id = "programmatic-profile-preserved",
                    Description = "programmatic",
                    Algorithm = "xor",
                    KeyHex = "CC",
                    FileNamePattern = "*.enc",
                    ValidateUnityHeader = true,
                };
                var userProfileC = new DecryptionProfile
                {
                    Id = "user-dir-c-stream",
                    Algorithm = "xor",
                    KeyHex = "DD",
                    FileNamePattern = "*.enc",
                    ValidateUnityHeader = true,
                };

                string fileA = Path.Combine(dirAProfiles, userProfileA.Id + ".json");
                string fileAOverride = Path.Combine(dirAProfiles, overriddenProfileFromA.Id + ".json");
                string variantFileA = Path.Combine(dirAVariants, "variant-a.json");
                string fileC = Path.Combine(dirCProfiles, userProfileC.Id + ".json");

                File.WriteAllText(fileA, JsonSerializer.Serialize(userProfileA));
                File.WriteAllText(fileAOverride, JsonSerializer.Serialize(overriddenProfileFromA));
                File.WriteAllText(variantFileA, JsonSerializer.Serialize(new
                {
                    chunkedCatalogVfs = new[]
                    {
                        new
                        {
                            profileId = "user-dir-a-vfs",
                            cipherKind = "ChaCha20",
                            keyHex = "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF",
                            initialCounter = 1u,
                            catalogNonceLength = 12,
                            entryNoncePrefix = 3,
                            verifyTrailingCrc32 = true
                        }
                    }
                }));
                File.WriteAllText(fileC, JsonSerializer.Serialize(userProfileC));

                DecryptionHelper.RegisterProfile(programmaticProfile);
                DecryptionHelper.RegisterProvider(programmaticProvider);

                Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, dirA);
                DecryptionHelper.EnsureLocalProfilesAndPluginsLoaded();

                Assert.Contains(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == userProfileA.Id);
                Assert.Contains(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == overriddenProfileFromA.Id && p.Description == "from-dir-a");
                Assert.Contains(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == programmaticProfile.Id);
                Assert.Contains(AssetStudio.Containers.ChunkedCatalogVfsRegistry.GetRegisteredProfiles(), p => p.ProfileId == "user-dir-a-vfs");
                Assert.Contains(DecryptionHelper.GetLoadedProfileFilePaths(), p => string.Equals(p, Path.GetFullPath(fileA), StringComparison.OrdinalIgnoreCase));
                Assert.Contains(DecryptionHelper.GetLoadedProfileFilePaths(), p => string.Equals(p, Path.GetFullPath(variantFileA), StringComparison.OrdinalIgnoreCase));
                Assert.Contains(DecryptionHelper.GetCustomProviders(), p => p.Id == pluginAssemblyName);
                Assert.Contains(DecryptionHelper.GetCustomProviders(), p => p.Id == programmaticProvider.Id);

                DecryptionHelper.RegisterProfile(new DecryptionProfile
                {
                    Id = overriddenProfileFromA.Id,
                    Description = "programmatic-override",
                    Algorithm = "xor",
                    KeyHex = "EE",
                    FileNamePattern = "*.enc",
                    ValidateUnityHeader = true,
                });

                Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, dirB);
                DecryptionHelper.EnsureLocalProfilesAndPluginsLoaded();

                Assert.DoesNotContain(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == userProfileA.Id);
                Assert.DoesNotContain(AssetStudio.Containers.ChunkedCatalogVfsRegistry.GetRegisteredProfiles(), p => p.ProfileId == "user-dir-a-vfs");
                Assert.DoesNotContain(DecryptionHelper.GetLoadedProfileFilePaths(), p => string.Equals(p, Path.GetFullPath(fileA), StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(DecryptionHelper.GetLoadedProfileFilePaths(), p => string.Equals(p, Path.GetFullPath(variantFileA), StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(DecryptionHelper.GetCustomProviders(), p => p.Id == pluginAssemblyName);
                Assert.Contains(DecryptionHelper.GetCustomProviders(), p => p.Id == programmaticProvider.Id);
                Assert.Contains(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == programmaticProfile.Id && p.Description == "programmatic");
                Assert.Contains(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == overriddenProfileFromA.Id && p.Description == "programmatic-override");

                Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, dirC);
                DecryptionHelper.EnsureLocalProfilesAndPluginsLoaded();

                Assert.Contains(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == userProfileC.Id);
                Assert.DoesNotContain(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == userProfileA.Id);
                Assert.DoesNotContain(DecryptionHelper.GetCustomProviders(), p => p.Id == pluginAssemblyName);
                Assert.Contains(DecryptionHelper.GetCustomProviders(), p => p.Id == programmaticProvider.Id);
                Assert.Contains(DecryptionHelper.GetLoadedProfileFilePaths(), p => string.Equals(p, Path.GetFullPath(fileC), StringComparison.OrdinalIgnoreCase));
                Assert.Contains(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == programmaticProfile.Id);
                Assert.Contains(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == overriddenProfileFromA.Id && p.Description == "programmatic-override");
            }
            finally
            {
                Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, previous);
                DecryptionHelper.Clear();
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void Cli_CaptureKeys_ValidatesItsArguments()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                Assert.Equal(CliRunner.ExitInvalidArguments, InvokeCli("capture-keys").ExitCode);
                Assert.Equal(CliRunner.ExitInvalidArguments, InvokeCli("capture-keys", "--timeout", "abc", root).ExitCode);
                Assert.Equal(CliRunner.ExitInvalidArguments, InvokeCli("capture-keys", "--timeout", "1", root).ExitCode);
                Assert.Equal(CliRunner.ExitInvalidArguments, InvokeCli("capture-keys", "--format", "csv", root).ExitCode);
                Assert.Equal(CliRunner.ExitInvalidArguments, InvokeCli("capture-keys", "--exe").ExitCode);
                Assert.Equal(CliRunner.ExitInvalidArguments, InvokeCli("capture-keys", "--bogus", root).ExitCode);
                Assert.Equal(CliRunner.ExitInvalidArguments, InvokeCli("capture-keys", Path.Combine(root, "nowhere"), root).ExitCode);
                Assert.Equal(CliRunner.ExitInvalidArguments, InvokeCli("capture-keys", Path.Combine(root, "nowhere")).ExitCode);

                if (GameKeyCapture.IsSupported)
                {
                    (int exit, string stdout, string stderr) = InvokeCli("capture-keys", root);
                    Assert.Equal(CliRunner.ExitRuntimeError, exit);
                    Assert.Contains("--exe", stderr, StringComparison.Ordinal);
                }

                Assert.Contains("capture-keys", InvokeCli("--help").StdOut, StringComparison.Ordinal);
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void Cli_ListReusesTheDecompressedCache_AndCanSkipIt()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            string? previousCache = Environment.GetEnvironmentVariable(CacheDirectoryVariable);
            try
            {
                string input = CreateEncryptedInput(root);
                string cacheDirectory = Path.Combine(root, "cache");
                Environment.SetEnvironmentVariable(CacheDirectoryVariable, cacheDirectory);
                string[] arguments = { "--no-local-profiles", "--profiles", Path.Combine(root, "profile.json") };

                (int exit, string first, string stderr) = InvokeCli(ArrayConcat("list", arguments, input));
                Assert.Equal(0, exit);
                Assert.Equal(string.Empty, stderr);
                Assert.Contains("Assets: 1", first, StringComparison.Ordinal);
                Assert.Contains(CacheAssetName, first, StringComparison.Ordinal);

                string blocks = LargestFile(cacheDirectory);
                var oldStamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(blocks, oldStamp);

                (exit, string second, _) = InvokeCli(ArrayConcat("list", arguments, input));
                Assert.Equal(0, exit);
                Assert.Equal(first, second);
                Assert.Equal(oldStamp, File.GetLastWriteTimeUtc(blocks));

                string freshDirectory = Path.Combine(root, "fresh");
                Environment.SetEnvironmentVariable(CacheDirectoryVariable, freshDirectory);
                (exit, string third, _) = InvokeCli(ArrayConcat("list", arguments, DisableCacheOption, input));
                Assert.Equal(0, exit);
                Assert.Equal(first, third);
                Assert.False(Directory.Exists(freshDirectory));

                string help = InvokeCli("--help").StdOut;
                Assert.Contains(DisableCacheOption, help, StringComparison.Ordinal);
                Assert.Contains(CacheDirectoryVariable, help, StringComparison.Ordinal);
            }
            finally
            {
                Environment.SetEnvironmentVariable(CacheDirectoryVariable, previousCache);
                DecryptionHelper.RemoveProfile(CacheTestProfileId);
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void Cli_UnusableCacheFolder_FallsBackToNoCache()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            string? previousCache = Environment.GetEnvironmentVariable(CacheDirectoryVariable);
            try
            {
                string input = Path.Combine(root, "input");
                Directory.CreateDirectory(input);
                File.WriteAllBytes(Path.Combine(input, "pack.bundle"), RuntimeGameCaptureTests.BuildLz4Bundle("CAB-plain", BuildTextAssetPayload()));
                string blocker = Path.Combine(root, "blocker");
                File.WriteAllText(blocker, string.Empty);
                Environment.SetEnvironmentVariable(CacheDirectoryVariable, Path.Combine(blocker, "cache"));

                (int exit, string stdout, string stderr) = InvokeCli("list", "--no-local-profiles", input);
                Assert.Equal(0, exit);
                Assert.Contains("Assets: 1", stdout, StringComparison.Ordinal);
                Assert.Contains(CacheAssetName, stdout, StringComparison.Ordinal);
                Assert.Contains("decompression cache unavailable", stderr, StringComparison.Ordinal);
            }
            finally
            {
                Environment.SetEnvironmentVariable(CacheDirectoryVariable, previousCache);
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        private const string CacheTestProfileId = "cli-cache-test";

        private static string CreateEncryptedInput(string root)
        {
            var random = new Random(121);
            byte[] key = new byte[32];
            byte[] iv = new byte[16];
            random.NextBytes(key);
            random.NextBytes(iv);
            File.WriteAllText(Path.Combine(root, "profile.json"), JsonSerializer.Serialize(new DecryptionProfile
            {
                Id = CacheTestProfileId,
                Algorithm = "aes-cbc",
                KeyHex = Convert.ToHexString(key),
                IvHex = Convert.ToHexString(iv),
                Padding = "pkcs7",
                FileNamePattern = "*.enc",
                ValidateUnityHeader = true,
            }));

            string input = Path.Combine(root, "input");
            Directory.CreateDirectory(input);
            byte[] plain = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-cache", BuildTextAssetPayload());
            File.WriteAllBytes(Path.Combine(input, "pack.enc"), RuntimeGameCaptureTests.EncryptAes(plain, key, iv, Array.Empty<byte>(), CipherMode.CBC, true, false));
            return input;
        }

        private const string CacheAssetName = "CliCache";

        private static byte[] BuildTextAssetPayload()
            => FormatsAndCliTests.BuildSerializedFileWithObjects(
                "2021.3.16f1",
                new[] { (30L, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary(CacheAssetName, "cached text"), true) });

        private static string[] ArrayConcat(string first, string[] middle, params string[] last)
            => new[] { first }.Concat(middle).Concat(last).ToArray();

        private static string LargestFile(string directory)
            => Directory.GetFiles(directory, "*", SearchOption.AllDirectories).OrderByDescending(path => new FileInfo(path).Length).First();

        [Fact]
        public void SavingACapturedProfile_ReplacesTheStaleOneForTheSameGame()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            string profilesDirectory = Path.Combine(root, "profiles");
            try
            {
                string bundleDirectory = RuntimeGameCaptureTests.CreateGameLayout(root);
                var random = new Random(111);
                CaptureResult firstCapture = Capture(bundleDirectory, random);
                GameCaptureTarget target = GameCaptureTarget.TryResolve(firstCapture.Files[0])!;
                DecryptionProfile first = GameKeyCapture.BuildProfile(target, firstCapture.Cipher);
                Assert.StartsWith(GameKeyCapture.CapturedProfilePrefix, first.Id, StringComparison.Ordinal);
                Assert.Equal(first.Id, GameKeyCapture.BuildProfile(target, firstCapture.Cipher).Id);

                string firstFile = GameKeyCapture.SaveProfile(first, profilesDirectory);
                Assert.Equal(Path.Combine(profilesDirectory, first.Id + ".json"), firstFile);

                CaptureResult secondCapture = Capture(bundleDirectory, random);
                DecryptionProfile second = GameKeyCapture.BuildProfile(target, secondCapture.Cipher);
                Assert.Equal(first.Id, second.Id);
                GameKeyCapture.SaveProfile(second, profilesDirectory);
                Assert.Equal(secondCapture.Key, Convert.FromHexString(DecryptionHelper.GetRegisteredProfiles().Single(p => p.Id == first.Id).KeyHex!));
                Assert.Single(Directory.GetFiles(profilesDirectory), file => Path.GetFileName(file).StartsWith(first.Id, StringComparison.Ordinal));

                var stale = new DecryptionProfile
                {
                    Id = GameKeyCapture.CapturedProfilePrefix + "aes-ctr-000000000000",
                    Algorithm = "aes-ctr",
                    KeyHex = Convert.ToHexString(secondCapture.Key),
                    IvFromStreamPrefix = true,
                    FileNamePattern = first.FileNamePattern,
                    PathPattern = first.PathPattern,
                    ValidateUnityHeader = true,
                };
                string staleFile = DecryptionHelper.SaveProfileToUserDirectory(stale, profilesDirectory);
                Assert.True(File.Exists(staleFile));

                GameKeyCapture.SaveProfile(first, profilesDirectory);
                Assert.DoesNotContain(DecryptionHelper.GetRegisteredProfiles(), p => p.Id == stale.Id);
                Assert.False(File.Exists(staleFile));
                Assert.Equal(firstCapture.Key, Convert.FromHexString(DecryptionHelper.GetRegisteredProfiles().Single(p => p.Id == first.Id).KeyHex!));
                Assert.Single(Directory.GetFiles(profilesDirectory));
            }
            finally
            {
                foreach (DecryptionProfile profile in DecryptionHelper.GetRegisteredProfiles().Where(GameKeyCapture.IsCapturedProfile))
                {
                    DecryptionHelper.RemoveProfile(profile.Id);
                }

                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void GameCaptureTarget_CanBeBuiltFromAChosenExecutable_ForFilesOutsideTheGameFolder()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            string? profileId = null;
            try
            {
                string gameDirectory = Path.Combine(root, "Games", GameName);
                string copies = Path.Combine(root, "copies", "EncryptedBundles");
                Directory.CreateDirectory(gameDirectory);
                Directory.CreateDirectory(copies);
                string executable = Path.Combine(gameDirectory, GameName + ".exe");
                File.WriteAllBytes(executable, new byte[] { 1, 2, 3 });
                CaptureResult capture = Capture(copies, new Random(121));

                Assert.Null(GameCaptureTarget.TryResolve(capture.Files[0]));
                GameCaptureTarget? target = GameCaptureTarget.FromExecutable(executable, capture.Files[0]);
                Assert.NotNull(target);
                Assert.Equal(gameDirectory, target!.GameDirectory);
                Assert.Equal(executable, target.ExecutablePath);
                Assert.Equal(2, target.SampleFiles.Count);
                Assert.Null(GameCaptureTarget.FromExecutable(Path.Combine(root, "missing.exe"), capture.Files[0]));
                Assert.Null(GameCaptureTarget.FromExecutable(executable, Path.Combine(root, "none.enc")));

                DecryptionProfile profile = GameKeyCapture.BuildProfile(target, capture.Cipher);
                Assert.True(profile.Validate(out string? error), error);
                Assert.Equal(copies.Replace('\\', '/') + "/*", profile.PathPattern);
                DecryptionHelper.RegisterProfile(profile);
                profileId = profile.Id;
                for (int i = 0; i < capture.Files.Length; i++)
                {
                    using var stream = File.OpenRead(capture.Files[i]);
                    using Stream? decoded = DecryptionHelper.CheckAndDecryptStream(stream, capture.Files[i], out string? providerId, out _);
                    Assert.Equal("DeclarativeProfile", providerId);
                    using var copy = new MemoryStream();
                    decoded!.CopyTo(copy);
                    Assert.Equal(capture.Plain[i], copy.ToArray());
                }
            }
            finally
            {
                if (profileId != null)
                {
                    DecryptionHelper.RemoveProfile(profileId);
                }

                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void DecryptionKeyDialog_LetsTheUserChooseTheGameExecutable()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string gameDirectory = Path.Combine(root, "Games", GameName);
                string copies = Path.Combine(root, "copies");
                Directory.CreateDirectory(gameDirectory);
                Directory.CreateDirectory(copies);
                string executable = Path.Combine(gameDirectory, GameName + ".exe");
                File.WriteAllBytes(executable, new byte[] { 1, 2, 3 });
                string encrypted = Path.Combine(copies, "pack.enc");
                File.WriteAllBytes(encrypted, new byte[96]);
                var barrier = new StreamEncryptionBarrier("EncryptedBundleContainer", encrypted, "Encrypted container", 0.9, "AA BB");
                var viewModel = new DecryptionKeyDialogViewModel(
                    new DecryptionDialogContext(false, root, 0, 1, 0.0, new[] { barrier }),
                    userProfilesDirectoryOverride: root);

                Assert.True(viewModel.ShowGameCaptureSection);
                Assert.False(viewModel.HasCaptureTarget);
                Assert.Contains("No game was found", viewModel.CaptureGameSummaryText, StringComparison.Ordinal);
                Assert.False(viewModel.CaptureFromGameCommand.CanExecute(null));
                Assert.True(viewModel.ChooseCaptureExecutableCommand.CanExecute(null));

                viewModel.SetCaptureExecutable(Path.Combine(root, "missing.exe"));
                Assert.True(viewModel.HasValidationError);
                Assert.False(viewModel.HasCaptureTarget);

                viewModel.SetCaptureExecutable(executable);
                Assert.False(viewModel.HasValidationError);
                Assert.True(viewModel.HasCaptureTarget);
                Assert.Contains(GameName, viewModel.CaptureGameSummaryText, StringComparison.Ordinal);
                Assert.True(viewModel.CaptureFromGameCommand.CanExecute(null));

                viewModel.SetCaptureExecutable(null);
                Assert.True(viewModel.HasValidationError);
                Assert.True(viewModel.HasCaptureTarget);
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task DecryptionKeyDialog_ReusesManagedProjectExecutableAndStartsPickerAtGameRoot()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string storeDir = Path.Combine(root, "Store");
                string gameRoot = Path.Combine(root, "SampleGame");
                string deepBundles = Path.Combine(gameRoot, "SampleGame_Data", "StreamingAssets", "aa", "StandaloneWindows64");
                Directory.CreateDirectory(deepBundles);

                string primaryExe = Path.Combine(gameRoot, "SampleGame.exe");
                string altExe = Path.Combine(gameRoot, "SampleGameAlt.exe");
                File.WriteAllBytes(primaryExe, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
                File.WriteAllBytes(altExe, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

                string encrypted = Path.Combine(deepBundles, "stage.bundle");
                File.WriteAllBytes(encrypted, new byte[96]);

                var store = new AssetStudio.ProjectStorage.ProjectManagerStore(storeDir);
                var project = new AssetStudio.ProjectStorage.ManagedProject
                {
                    Name = "SampleGame",
                    ProjectRoot = gameRoot
                };
                store.SaveProject(project);

                // ProjectManagerStore automatically persists & resolves the game executable from ManagedProjects!
                var loaded = store.GetProject(project.Id);
                Assert.NotNull(loaded);
                Assert.Equal(Path.GetFullPath(primaryExe), loaded!.GameExecutablePath);
                Assert.Equal(Path.GetFullPath(primaryExe), store.ResolveProjectExecutablePathByRoot(deepBundles));

                string? savedFromCallback = null;
                var fakeDialogs = new CapturingPickerDialogService(altExe);
                var barrier = new StreamEncryptionBarrier("EncryptedBundleContainer", encrypted, "Encrypted container", 0.9, "AA BB");
                var vm = new DecryptionKeyDialogViewModel(
                    new DecryptionDialogContext(
                        IsInitialLoadPrompt: false,
                        ProjectRoot: gameRoot,
                        ReadableAssetFileCount: 10,
                        EncryptedFileCount: 1,
                        CoveragePercent: 90.9,
                        DetectedBarriers: new[] { barrier },
                        KnownGameExecutablePath: store.ResolveProjectExecutablePath(loaded, gameRoot),
                        OnGameExecutableSelected: chosen =>
                        {
                            savedFromCallback = chosen;
                            store.SaveProjectExecutablePath(project.Id, chosen);
                        }),
                    dialogService: fakeDialogs,
                    userProfilesDirectoryOverride: root);

                // Auto-resolved directly from ManagedProjects without forcing user to re-pick!
                Assert.True(vm.HasCaptureTarget);
                Assert.Contains("SampleGame", vm.CaptureGameSummaryText, StringComparison.Ordinal);

                // Choosing another executable opens picker at game root (NOT deepBundles!) and persists back to ManagedProjects
                await vm.ChooseCaptureExecutableCommand.ExecuteAsync(null);
                Assert.NotNull(fakeDialogs.LastRequest);
                Assert.Equal(Path.GetFullPath(gameRoot), Path.GetFullPath(fakeDialogs.LastRequest!.SuggestedStartDirectory!));
                Assert.Equal(Path.GetFullPath(altExe), savedFromCallback);
                Assert.Contains("SampleGameAlt", vm.CaptureGameSummaryText, StringComparison.Ordinal);
                Assert.Contains("SampleGameAlt.exe", vm.CaptureStatusText, StringComparison.Ordinal);
                Assert.Equal(Path.GetFullPath(altExe), store.GetProject(project.Id)!.GameExecutablePath);

                // Invalid executable reports visible status directly inside the Capture card as well as ValidationError
                vm.SetCaptureExecutable(Path.Combine(root, "does-not-exist.exe"));
                Assert.True(vm.HasValidationError);
                Assert.True(vm.HasCaptureStatusText);
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        private sealed class CapturingPickerDialogService : AssetStudio.Avalonia.Services.IDialogService
        {
            private readonly string _fileToReturn;

            public CapturingPickerDialogService(string fileToReturn)
            {
                _fileToReturn = fileToReturn;
            }

            public AssetStudio.Avalonia.Services.FilePickerRequest? LastRequest { get; private set; }

            public Task<IReadOnlyList<string>> PickOpenFilesAsync(AssetStudio.Avalonia.Services.FilePickerRequest request)
            {
                LastRequest = request;
                return Task.FromResult<IReadOnlyList<string>>(new[] { _fileToReturn });
            }

            public Task<string?> PickOpenFolderAsync(AssetStudio.Avalonia.Services.FolderPickerRequest request) => Task.FromResult<string?>(null);
            public Task<string?> PickSaveFileAsync(AssetStudio.Avalonia.Services.SaveFilePickerRequest request) => Task.FromResult<string?>(null);
            public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
            public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
            public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
            public Task<AssetStudio.Avalonia.RiskyLoadChoice> ShowRiskyLoadDialogAsync(string title, string message) => Task.FromResult(AssetStudio.Avalonia.RiskyLoadChoice.Cancel);
            public Task<bool> ShowExportOptionsAsync(AssetStudio.ProjectStorage.AppSettings settings) => Task.FromResult(false);
            public Task<AssetStudio.Avalonia.Services.ProjectManagerDialogResult?> ShowProjectManagerAsync(string? activeProjectPath) => Task.FromResult<AssetStudio.Avalonia.Services.ProjectManagerDialogResult?>(null);
            public Task<bool> CopyTextToClipboardAsync(string text) => Task.FromResult(false);
            public Task<bool> OpenPathInExplorerAsync(string path) => Task.FromResult(false);
            public Task<bool> RevealFileInExplorerAsync(string filePath) => Task.FromResult(false);
            public Task<bool> OpenUrlAsync(string url) => Task.FromResult(false);
        }

        [Fact]
        public void GameMemoryCapture_ScansTheMemoryOfARealProcess()
        {
            if (!GameKeyCapture.IsSupported)
            {
                return;
            }

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            var random = new Random(131);
            try
            {
                byte[] key = new byte[32];
                random.NextBytes(key);
                CaptureResult capture = Capture(root, random, key);
                string otherDirectory = Path.Combine(root, "other");
                Directory.CreateDirectory(otherDirectory);
                CaptureResult other = Capture(otherDirectory, random);
                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(key).AddArray(new byte[32]);
                image.AddDump(RuntimeGameCaptureTests.MakeDump(capture.Plain[1], 8184));
                image.AddDump(RuntimeGameCaptureTests.MakeDump(capture.Plain[0], capture.Plain[0].Length));
                byte[] pinnedBytes = image.ToArray();
                GCHandle pinned = GCHandle.Alloc(pinnedBytes, GCHandleType.Pinned);
                try
                {
                    long address = pinned.AddrOfPinnedObject().ToInt64();
                    GameMemoryScanResult result = GameMemoryCapture.ScanProcess(
                        Environment.ProcessId,
                        KeyValidationContext.Create(KeyValidationContext.LoadTails(capture.Files), capture.Files, null),
                        GameMemoryCapture.DefaultDumpBytes,
                        CancellationToken.None,
                        address & ~0xFFFL,
                        address + pinnedBytes.Length + 4096);

                    CapturedKey found = Assert.Single(result.Keys, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                    Assert.Equal(CapturedCipherKind.Aes, found.Kind);
                    Assert.Equal(CapturedCipherMode.Cbc, found.Mode);
                    Assert.True(found.Padding);
                    Assert.Contains(result.Dumps, dump => dump.DeclaredSize == capture.Plain[1].Length
                        && dump.Data.AsSpan(0, 8184).SequenceEqual(capture.Plain[1].AsSpan(0, 8184)));
                    Assert.Contains(result.Dumps, dump => dump.DeclaredSize == capture.Plain[0].Length
                        && dump.Data.AsSpan(0, capture.Plain[0].Length).SequenceEqual(capture.Plain[0]));

                    Assert.False(RuntimeCipherRecovery.TryRecover(found, other.Files, result.Dumps, out _));
                    Assert.True(RuntimeCipherRecovery.TryRecover(found, capture.Files, result.Dumps, out CapturedCipher? recovered) && recovered != null);
                    Assert.Equal(capture.Files.Length, RuntimeCipherRecovery.ValidateOnFiles(recovered!, capture.Files, out int filesChecked));
                    Assert.Equal(capture.Files.Length, filesChecked);
                }
                finally
                {
                    pinned.Free();
                }

                GC.KeepAlive(pinnedBytes);
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void Cli_CaptureKeys_CapturesFromARunningProcess_OnLinux()
        {
            if (!OperatingSystem.IsLinux() || !HasPerl())
            {
                return;
            }

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            string userDirectory = Path.Combine(root, "userdata");
            string? previous = Environment.GetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable);
            try
            {
                Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, userDirectory);
                var random = new Random(141);
                byte[] key = new byte[32];
                random.NextBytes(key);
                string gameDirectory = Path.Combine(root, "FakeGame");
                string bundleDirectory = Path.Combine(gameDirectory, "FakeGame_Data", "StreamingAssets", "EncryptedBundles");
                Directory.CreateDirectory(bundleDirectory);
                CaptureResult capture = Capture(bundleDirectory, random, key);
                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(key).AddArray(new byte[32]);
                image.AddDump(RuntimeGameCaptureTests.MakeDump(capture.Plain[1], 8184));
                image.AddDump(RuntimeGameCaptureTests.MakeDump(capture.Plain[0], capture.Plain[0].Length));
                File.WriteAllBytes(Path.Combine(gameDirectory, "image.bin"), image.ToArray());
                string executable = Path.Combine(gameDirectory, "FakeGame");
                File.WriteAllText(executable, "#!/bin/sh\nexec perl -e 'my $f = shift; open(my $h, \"<\", $f) or die $!; binmode $h; local $/; my $d = <$h>; $SIG{TERM} = sub { exit 0 }; $SIG{INT} = sub { exit 0 }; sleep 600;' \"$(dirname \"$0\")/image.bin\"\n");
                MakeExecutable(executable);
                GC.Collect();
                GC.WaitForPendingFinalizers();

                (int exit, string stdout, string stderr) = InvokeCli("capture-keys", bundleDirectory, "--timeout", "60", "--format", "json");
                Assert.True(exit == 0, stderr + stdout);
                using JsonDocument report = JsonDocument.Parse(stdout);
                Assert.Equal("Succeeded", report.RootElement.GetProperty("status").GetString());
                string? profilePath = report.RootElement.GetProperty("profilePath").GetString();
                Assert.NotNull(profilePath);
                Assert.StartsWith(userDirectory, profilePath, StringComparison.Ordinal);
                Assert.True(File.Exists(profilePath), profilePath);
                for (int i = 0; i < capture.Files.Length; i++)
                {
                    using var stream = File.OpenRead(capture.Files[i]);
                    using Stream? decoded = DecryptionHelper.CheckAndDecryptStream(stream, capture.Files[i], out string? providerId, out _);
                    Assert.Equal("DeclarativeProfile", providerId);
                    using var copy = new MemoryStream();
                    decoded!.CopyTo(copy);
                    Assert.Equal(capture.Plain[i], copy.ToArray());
                }

                Assert.False(GameKeyCapture.IsRunning(GameCaptureTarget.TryResolve(capture.Files[0])!));
            }
            finally
            {
                Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, previous);
                foreach (DecryptionProfile profile in DecryptionHelper.GetRegisteredProfiles().Where(GameKeyCapture.IsCapturedProfile))
                {
                    DecryptionHelper.RemoveProfile(profile.Id);
                }

                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task GameKeyCapture_ProcessExitDuringRestart_DoesNotTriggerAntiCheat_AndCapturesFromRelaunchedProcess()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDirectory = RuntimeGameCaptureTests.CreateGameLayout(root);
                var random = new Random(211);
                byte[] key = new byte[32];
                random.NextBytes(key);
                CaptureResult capture = Capture(bundleDirectory, random, key);
                GameCaptureTarget target = GameCaptureTarget.TryResolve(capture.Files[0])!;

                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(key).AddArray(new byte[32]);
                image.AddDump(RuntimeGameCaptureTests.MakeDump(capture.Plain[1], 8184));
                image.AddDump(RuntimeGameCaptureTests.MakeDump(capture.Plain[0], capture.Plain[0].Length));
                byte[] memoryBytes = image.ToArray();

                const int initialPid = 41001;
                const int terminatingPid = 41002;
                const int crashHandlerPid = 41003;
                const int relaunchedPid = 41004;

                var ownedSteps = new Queue<IReadOnlyList<CapturedProcessInfo>>(new IReadOnlyList<CapturedProcessInfo>[]
                {
                    new[] { new CapturedProcessInfo(initialPid, GameName, target.ExecutablePath, 80_000_000) },
                    new[] { new CapturedProcessInfo(initialPid, GameName, target.ExecutablePath, 80_000_000) },
                    Array.Empty<CapturedProcessInfo>(),
                    new[] { new CapturedProcessInfo(crashHandlerPid, "UnityCrashHandler64", Path.Combine(target.GameDirectory, "UnityCrashHandler64.exe"), 250_000_000) },
                    new[] { new CapturedProcessInfo(terminatingPid, GameName, target.ExecutablePath, 60_000_000) },
                    new[]
                    {
                        new CapturedProcessInfo(crashHandlerPid, "UnityCrashHandler64", Path.Combine(target.GameDirectory, "UnityCrashHandler64.exe"), 300_000_000),
                        new CapturedProcessInfo(relaunchedPid, GameName, target.ExecutablePath, 90_000_000),
                    },
                });

                int initialScans = 0;
                var scannedPids = new List<int>();
                var progressMessages = new List<string>();
                using var runtime = new FakeGameCaptureRuntime(
                    ownedSteps,
                    isAlive: pid => pid == relaunchedPid || pid == crashHandlerPid,
                    scan: (pid, validation, maxDumpBytes) =>
                    {
                        scannedPids.Add(pid);
                        if (pid == initialPid)
                        {
                            initialScans++;
                            if (initialScans == 1)
                            {
                                return new GameMemoryScanResult(Array.Empty<CapturedKey>(), Array.Empty<PlaintextBundleDump>());
                            }

                            throw new GameMemoryAccessException(ProcessMemoryReader.WindowsErrorInvalidParameter, processExited: true);
                        }

                        if (pid == terminatingPid)
                        {
                            throw new GameMemoryAccessException(ProcessMemoryReader.WindowsErrorAccessDenied, processExited: false);
                        }

                        var keys = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
                        var dumps = new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal);
                        GameMemoryCapture.ScanBuffer(memoryBytes, validation, maxDumpBytes, keys, dumps);
                        return new GameMemoryScanResult(keys.Values.ToArray(), dumps.Values.ToArray());
                    });

                GameCaptureResult result = await GameKeyCapture.RunAsync(
                    target,
                    new SyncProgress<GameCaptureProgress>(p => progressMessages.Add(p.Message)),
                    TimeSpan.FromSeconds(10),
                    CancellationToken.None,
                    runtime);

                Assert.Equal(GameCaptureStatus.Succeeded, result.Status);
                Assert.NotNull(result.Profile);
                Assert.Equal(2, result.ValidatedFiles);
                Assert.DoesNotContain(crashHandlerPid, scannedPids);
                Assert.Contains(relaunchedPid, scannedPids);
                Assert.Contains(progressMessages, msg => msg.Contains("Waiting for the game to restart", StringComparison.Ordinal));
                Assert.True(runtime.Closed);
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task GameKeyCapture_PersistentAccessDeniedOnLiveProcess_AbortsAsAntiCheatDetected_WithNativeErrorCode()
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDirectory = RuntimeGameCaptureTests.CreateGameLayout(root);
                CaptureResult capture = Capture(bundleDirectory, new Random(221));
                GameCaptureTarget target = GameCaptureTarget.TryResolve(capture.Files[0])!;

                const int protectedPid = 42001;
                var liveProcess = new[] { new CapturedProcessInfo(protectedPid, GameName, target.ExecutablePath, 120_000_000) };
                var ownedSteps = new Queue<IReadOnlyList<CapturedProcessInfo>>(new IReadOnlyList<CapturedProcessInfo>[]
                {
                    liveProcess,
                    liveProcess,
                    liveProcess,
                    liveProcess,
                });

                int scanAttempts = 0;
                using var runtime = new FakeGameCaptureRuntime(
                    ownedSteps,
                    isAlive: pid => pid == protectedPid,
                    scan: (_, _, _) =>
                    {
                        scanAttempts++;
                        throw new GameMemoryAccessException(ProcessMemoryReader.WindowsErrorAccessDenied, processExited: false);
                    });

                GameCaptureResult result = await GameKeyCapture.RunAsync(
                    target,
                    progress: null,
                    TimeSpan.FromSeconds(10),
                    CancellationToken.None,
                    runtime);

                Assert.Equal(GameCaptureStatus.AntiCheatDetected, result.Status);
                Assert.Equal(GameKeyCapture.RequiredConsecutiveAccessDeniedChecks, scanAttempts);
                Assert.Contains("OS error 5", result.Message, StringComparison.Ordinal);
                Assert.True(runtime.Closed);

                // Verify platform-specific OS error classification for both Windows and Linux error codes.
                Assert.True(ProcessMemoryReader.IsProcessExitedError(ProcessMemoryReader.WindowsErrorInvalidParameter, isWindows: true));
                Assert.False(ProcessMemoryReader.IsAccessDeniedError(ProcessMemoryReader.WindowsErrorInvalidParameter, isWindows: true));
                Assert.True(ProcessMemoryReader.IsAccessDeniedError(ProcessMemoryReader.WindowsErrorAccessDenied, isWindows: true));
                Assert.False(ProcessMemoryReader.IsProcessExitedError(ProcessMemoryReader.WindowsErrorAccessDenied, isWindows: true));

                Assert.True(ProcessMemoryReader.IsProcessExitedError(ProcessMemoryReader.LinuxErrorSrch, isWindows: false));
                Assert.True(ProcessMemoryReader.IsProcessExitedError(ProcessMemoryReader.LinuxErrorNoEnt, isWindows: false));
                Assert.False(ProcessMemoryReader.IsAccessDeniedError(ProcessMemoryReader.LinuxErrorSrch, isWindows: false));
                Assert.True(ProcessMemoryReader.IsAccessDeniedError(ProcessMemoryReader.LinuxErrorAcces, isWindows: false));
                Assert.True(ProcessMemoryReader.IsAccessDeniedError(ProcessMemoryReader.LinuxErrorPerm, isWindows: false));
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void GameKeyCapture_DeprioritizesAndSkipsAuxiliaryCrashHandlerProcesses()
        {
            string fakeRoot = Path.Combine(Path.GetTempPath(), "SampleGame");
            var crashHandler64 = new CapturedProcessInfo(101, "UnityCrashHandler64", Path.Combine(fakeRoot, "UnityCrashHandler64.exe"), 512_000_000);
            var crashHandler32 = new CapturedProcessInfo(102, "UnityCrashHandler32", Path.Combine(fakeRoot, "UnityCrashHandler32.exe"), 256_000_000);
            var shaderCompiler = new CapturedProcessInfo(103, "UnityShaderCompiler", Path.Combine(fakeRoot, "UnityShaderCompiler.exe"), 400_000_000);
            var mainGame = new CapturedProcessInfo(104, "SampleGame", Path.Combine(fakeRoot, "SampleGame.exe"), 40_000_000);
            var helperWorker = new CapturedProcessInfo(105, "HelperWorker", Path.Combine(fakeRoot, "HelperWorker.exe"), 200_000_000);

            // Auxiliary crash handlers alone never become the primary scan target.
            Assert.Null(GameKeyCapture.SelectPrimaryProcess(new[] { crashHandler64, crashHandler32, shaderCompiler }, "SampleGame"));

            // Main game process beats larger auxiliary crash handlers and larger unrelated helper processes.
            CapturedProcessInfo? selected = GameKeyCapture.SelectPrimaryProcess(
                new[] { crashHandler64, helperWorker, mainGame },
                "SampleGame");
            Assert.NotNull(selected);
            Assert.Equal(mainGame.Id, selected!.Value.Id);

            // When no process matches the executable name (e.g. wrapper/interpreter process), pick the largest non-auxiliary process.
            CapturedProcessInfo? fallback = GameKeyCapture.SelectPrimaryProcess(
                new[] { crashHandler64, helperWorker },
                "SampleGame");
            Assert.NotNull(fallback);
            Assert.Equal(helperWorker.Id, fallback!.Value.Id);
        }

        [Theory]
        [InlineData(false, false, 0u, 0, 5)]
        [InlineData(false, true, 0u, 256, 5)]
        [InlineData(true, false, 0u, 256, 5)]
        [InlineData(true, true, 1u, 0, 11)]
        public async Task NonBlockAligned_AesCtr_Bundles_CaptureRecoverAndDecryptEndToEnd(
            bool ivFromStreamPrefix,
            bool counterLittleEndian,
            uint counterStart,
            int maskLength,
            int targetRemainder)
        {
            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            string? profileId = null;
            try
            {
                string bundleDirectory = RuntimeGameCaptureTests.CreateGameLayout(root);
                var random = new Random(311 + (ivFromStreamPrefix ? 10 : 0) + (counterLittleEndian ? 20 : 0) + maskLength);
                byte[] key = new byte[32];
                byte[] iv = new byte[16];
                byte[] mask = new byte[maskLength];
                random.NextBytes(key);
                random.NextBytes(iv);
                random.NextBytes(mask);

                byte[] smallPlain = BuildBundleWithRemainder(2800, targetRemainder, seed: 31);
                byte[] bigPlain = BuildBundleWithRemainder(20000, targetRemainder, seed: 32);
                Assert.Equal(targetRemainder, smallPlain.Length % 16);
                Assert.Equal(targetRemainder, bigPlain.Length % 16);

                string smallPath = Path.Combine(bundleDirectory, "small_ctr.enc");
                string bigPath = Path.Combine(bundleDirectory, "big_ctr.enc");
                File.WriteAllBytes(smallPath, EncryptAesCtrWithOptionalPrefix(smallPlain, key, iv, mask, counterStart, counterLittleEndian, ivFromStreamPrefix));
                File.WriteAllBytes(bigPath, EncryptAesCtrWithOptionalPrefix(bigPlain, key, iv, mask, counterStart, counterLittleEndian, ivFromStreamPrefix));

                Assert.NotEqual(0, new FileInfo(smallPath).Length % 16);
                Assert.NotEqual(0, new FileInfo(bigPath).Length % 16);

                // GameCaptureTarget accepts non-16B-aligned encrypted bundles via both TryResolve and FromExecutable.
                GameCaptureTarget? target = GameCaptureTarget.TryResolve(smallPath);
                Assert.NotNull(target);
                Assert.Equal(2, target!.SampleFiles.Count);

                GameCaptureTarget? fromExe = GameCaptureTarget.FromExecutable(target.ExecutablePath, smallPath);
                Assert.NotNull(fromExe);
                Assert.Equal(2, fromExe!.SampleFiles.Count);

                // PKCS7 tails are empty for pure stream-cipher bundles, yet KnownPlainProbes + recovery succeed.
                List<FileTail> tails = KeyValidationContext.LoadTails(target.SampleFiles);
                Assert.Empty(tails);

                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(key).AddArray(new byte[32]);
                image.AddDump(RuntimeGameCaptureTests.MakeDump(bigPlain, 8184));
                image.AddDump(RuntimeGameCaptureTests.MakeDump(smallPlain, smallPlain.Length));
                byte[] memoryBytes = image.ToArray();

                // First scan discovers plaintext dumps; second scan builds KnownPlainProbes and captures the CTR key.
                var initialKeys = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
                var initialDumps = new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal);
                GameMemoryCapture.ScanBuffer(
                    memoryBytes,
                    KeyValidationContext.Create(tails, target.SampleFiles, null),
                    GameMemoryCapture.DefaultDumpBytes,
                    initialKeys,
                    initialDumps);
                Assert.Empty(initialKeys);
                Assert.Equal(2, initialDumps.Count);

                KeyValidationContext probeContext = KeyValidationContext.Create(tails, target.SampleFiles, initialDumps.Values.ToArray());
                Assert.NotEmpty(probeContext.Probes);
                Assert.All(probeContext.Probes, probe => Assert.False(probe.BlockAligned));

                var probedKeys = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
                GameMemoryCapture.ScanBuffer(memoryBytes, probeContext, GameMemoryCapture.DefaultDumpBytes, probedKeys, new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal));
                CapturedKey capturedKey = Assert.Single(probedKeys.Values);
                Assert.Equal(key, capturedKey.Key);
                Assert.Equal(CapturedCipherKind.Aes, capturedKey.Kind);
                Assert.Equal(CapturedCipherMode.Ctr, capturedKey.Mode);
                Assert.False(capturedKey.Padding);
                Assert.Equal(counterLittleEndian, capturedKey.CounterLittleEndian);

                // RuntimeCipherRecovery recovers exact IV, mask, and decrypts bit-for-bit identically through TryOpenDecoded.
                Assert.True(RuntimeCipherRecovery.TryRecover(capturedKey, target.SampleFiles, initialDumps.Values.ToArray(), out CapturedCipher? recovered));
                Assert.NotNull(recovered);
                Assert.Equal(ivFromStreamPrefix, recovered!.IvFromStreamPrefix);
                Assert.Equal(mask, recovered.Mask);
                if (!ivFromStreamPrefix && counterStart == 0)
                {
                    Assert.Equal(iv, recovered.FixedIv);
                }

                foreach ((string filePath, byte[] expectedPlain) in new[] { (smallPath, smallPlain), (bigPath, bigPlain) })
                {
                    using var raw = File.OpenRead(filePath);
                    Assert.True(RuntimeCipherRecovery.TryOpenDecoded(raw, recovered, out Stream decoded));
                    using (decoded)
                    {
                        using var copy = new MemoryStream();
                        decoded.CopyTo(copy);
                        Assert.Equal(expectedPlain, copy.ToArray());
                    }
                }

                // Full GameKeyCapture.RunAsync must NOT abort with NoSuitableFiles when tails are empty.
                var liveProcess = new[] { new CapturedProcessInfo(43001, GameName, target.ExecutablePath, 100_000_000) };
                using var runtime = new FakeGameCaptureRuntime(
                    new Queue<IReadOnlyList<CapturedProcessInfo>>(new IReadOnlyList<CapturedProcessInfo>[] { liveProcess, liveProcess, liveProcess }),
                    isAlive: _ => true,
                    scan: (_, validation, maxDumpBytes) =>
                    {
                        var k = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
                        var d = new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal);
                        GameMemoryCapture.ScanBuffer(memoryBytes, validation, maxDumpBytes, k, d);
                        return new GameMemoryScanResult(k.Values.ToArray(), d.Values.ToArray());
                    });

                GameCaptureResult captureResult = await GameKeyCapture.RunAsync(target, progress: null, TimeSpan.FromSeconds(10), CancellationToken.None, runtime);
                Assert.Equal(GameCaptureStatus.Succeeded, captureResult.Status);
                Assert.NotNull(captureResult.Profile);
                Assert.Equal(2, captureResult.ValidatedFiles);

                DecryptionProfile profile = GameKeyCapture.BuildProfile(target, recovered);
                Assert.True(profile.Validate(out string? validationError), validationError);
                Assert.Equal("aes-ctr", profile.Algorithm);
                Assert.Equal(ivFromStreamPrefix, profile.IvFromStreamPrefix);

                DecryptionHelper.RegisterProfile(profile);
                profileId = profile.Id;
                foreach ((string filePath, byte[] expectedPlain) in new[] { (smallPath, smallPlain), (bigPath, bigPlain) })
                {
                    using var raw = File.OpenRead(filePath);
                    using Stream? decoded = DecryptionHelper.CheckAndDecryptStream(raw, filePath, out string? providerId, out _);
                    Assert.Equal("DeclarativeProfile", providerId);
                    Assert.NotNull(decoded);
                    using var copy = new MemoryStream();
                    decoded!.CopyTo(copy);
                    Assert.Equal(expectedPlain, copy.ToArray());
                }
            }
            finally
            {
                if (profileId != null)
                {
                    DecryptionHelper.RemoveProfile(profileId);
                }

                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        private static byte[] BuildBundleWithRemainder(int startLength, int remainder, int seed)
        {
            for (int length = startLength; length < startLength + 128; length++)
            {
                byte[] bundle = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-ctr-" + seed, length, seed);
                if (bundle.Length % 16 == remainder)
                {
                    return bundle;
                }
            }

            throw new InvalidOperationException($"Could not build a bundle with length % 16 == {remainder}.");
        }

        private static byte[] EncryptAesCtrWithOptionalPrefix(
            byte[] plain,
            byte[] key,
            byte[] iv,
            byte[] mask,
            uint counterStart,
            bool littleEndian,
            bool ivPrefix)
        {
            var output = new byte[plain.Length];
            using var aes = Aes.Create();
            aes.Key = key;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            Span<byte> counter = stackalloc byte[16];
            Span<byte> keystream = stackalloc byte[16];
            for (int offset = 0; offset < plain.Length; offset += 16)
            {
                GameMemoryCapture.BuildCounterBlock(iv, (ulong)(offset / 16) + counterStart, littleEndian, counter);
                aes.EncryptEcb(counter, keystream, PaddingMode.None);
                for (int i = 0; i < 16 && offset + i < plain.Length; i++)
                {
                    byte masked = (byte)(plain[offset + i] ^ (offset + i < mask.Length ? mask[offset + i] : 0));
                    output[offset + i] = (byte)(masked ^ keystream[i]);
                }
            }

            return ivPrefix ? iv.Concat(output).ToArray() : output;
        }

        private sealed class SyncProgress<T> : IProgress<T>
        {
            private readonly Action<T> handler;

            public SyncProgress(Action<T> handler) => this.handler = handler;

            public void Report(T value) => handler(value);
        }

        private sealed class FakeGameCaptureRuntime : IGameCaptureRuntime
        {
            private readonly Queue<IReadOnlyList<CapturedProcessInfo>> ownedSteps;
            private readonly Func<int, bool> isAlive;
            private readonly Func<int, KeyValidationContext, int, GameMemoryScanResult> scan;
            private IReadOnlyList<CapturedProcessInfo> lastOwned = Array.Empty<CapturedProcessInfo>();

            public FakeGameCaptureRuntime(
                Queue<IReadOnlyList<CapturedProcessInfo>> ownedSteps,
                Func<int, bool> isAlive,
                Func<int, KeyValidationContext, int, GameMemoryScanResult> scan)
            {
                this.ownedSteps = ownedSteps;
                this.isAlive = isAlive;
                this.scan = scan;
            }

            public bool Closed { get; private set; }
            public bool IsSupported => true;
            public TimeSpan EarlyExitGrace => TimeSpan.FromSeconds(10);
            public TimeSpan PollDelay => TimeSpan.FromMilliseconds(5);
            public TimeSpan EmptyProcessPollDelay => TimeSpan.FromMilliseconds(5);
            public TimeSpan AccessDeniedRetryDelay => TimeSpan.FromMilliseconds(5);

            public bool TryDetectAntiCheat(string gameDirectory, out string reason)
            {
                reason = string.Empty;
                return false;
            }

            public bool IsAlreadyRunning(GameCaptureTarget target) => false;

            public bool TryLaunch(GameCaptureTarget target, out int launchedId, out string? error)
            {
                launchedId = 41001;
                error = null;
                return true;
            }

            public IReadOnlyList<CapturedProcessInfo> RefreshOwned()
            {
                if (ownedSteps.Count > 0)
                {
                    lastOwned = ownedSteps.Dequeue();
                }

                return lastOwned;
            }

            public bool IsProcessAlive(int processId) => isAlive(processId);
            public bool IsProcessExitedError(int nativeErrorCode) => ProcessMemoryReader.IsProcessExitedError(nativeErrorCode, isWindows: true);
            public bool IsAccessDeniedError(int nativeErrorCode) => ProcessMemoryReader.IsAccessDeniedError(nativeErrorCode, isWindows: true);

            public GameMemoryScanResult ScanProcess(int processId, KeyValidationContext validation, int maxDumpBytes, CancellationToken cancellationToken)
                => scan(processId, validation, maxDumpBytes);

            public Task CloseAllAsync()
            {
                Closed = true;
                return Task.CompletedTask;
            }

            public void Dispose()
            {
            }
        }

        private sealed record CaptureResult(CapturedCipher Cipher, byte[] Key, string[] Files, byte[][] Plain);

        private static CaptureResult Capture(string directory, Random random, byte[]? key = null)
        {
            key ??= new byte[32];
            random.NextBytes(key);
            byte[] iv = new byte[16];
            byte[] mask = new byte[256];
            random.NextBytes(iv);
            random.NextBytes(mask);
            byte[][] plain = { RuntimeGameCaptureTests.BuildBundle(2800, 1, 9), RuntimeGameCaptureTests.BuildBundle(20000, 1, 8) };
            string[] files = { Path.Combine(directory, "small.enc"), Path.Combine(directory, "big.enc") };
            for (int i = 0; i < files.Length; i++)
            {
                File.WriteAllBytes(files[i], RuntimeGameCaptureTests.EncryptAes(plain[i], key, iv, mask, CipherMode.CBC, true, false));
            }

            var image = new RuntimeGameCaptureTests.ManagedImage(random);
            image.AddArray(key).AddArray(new byte[32]);
            image.AddDump(RuntimeGameCaptureTests.MakeDump(plain[1], 8184));
            image.AddDump(RuntimeGameCaptureTests.MakeDump(plain[0], plain[0].Length));
            var keys = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
            var dumps = new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal);
            GameMemoryCapture.ScanBuffer(
                image.ToArray(),
                KeyValidationContext.Create(KeyValidationContext.LoadTails(files), files, null),
                GameMemoryCapture.DefaultDumpBytes,
                keys,
                dumps);
            CapturedKey capturedKey = Assert.Single(keys.Values);
            Assert.True(key.SequenceEqual(capturedKey.Key));
            Assert.True(RuntimeCipherRecovery.TryRecover(capturedKey, files, dumps.Values.ToList(), out CapturedCipher? cipher));
            return new CaptureResult(cipher!, key, files, plain);
        }

        private static (int ExitCode, string StdOut, string StdErr) InvokeCli(params string[] args)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = CliRunner.Run(args, stdout, stderr);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }

        private static bool HasPerl()
        {
            try
            {
                using Process? process = Process.Start(new ProcessStartInfo("perl", "-e1") { UseShellExecute = false, RedirectStandardOutput = true });
                if (process == null)
                {
                    return false;
                }

                process.StandardOutput.ReadToEnd();
                return process.WaitForExit(5000) && process.ExitCode == 0;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                return false;
            }
        }

        [SupportedOSPlatform("linux")]
        private static void MakeExecutable(string path)
            => File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        private sealed class NoOpStreamTransformProvider : IStreamTransformProvider
        {
            public NoOpStreamTransformProvider(string id) => Id = id;
            public string Id { get; }
            public int Priority => 500;
            public Stream? TryTransform(Stream stream, string filePath, ReadOnlySpan<byte> initialHeader) => null;
        }

        private static void EmitSyntheticDecryptionPluginDll(string dllPath, string assemblyName)
        {
            string coreLocation = typeof(IStreamTransformProvider).Assembly.Location;
            using var coreAsm = AssemblyDefinition.ReadAssembly(coreLocation);
            TypeDefinition ifaceDef = coreAsm.MainModule.GetType("AssetStudio.IStreamTransformProvider")
                ?? throw new InvalidOperationException("Unable to locate IStreamTransformProvider metadata.");

            using var pluginAsm = AssemblyDefinition.CreateAssembly(
                new AssemblyNameDefinition(assemblyName, new Version(1, 0, 0, 0)),
                assemblyName + ".dll",
                ModuleKind.Dll);
            ModuleDefinition module = pluginAsm.MainModule;

            TypeReference objectRef = module.TypeSystem.Object;
            TypeReference voidRef = module.TypeSystem.Void;
            TypeReference stringRef = module.TypeSystem.String;
            TypeReference int32Ref = module.TypeSystem.Int32;
            TypeReference ifaceRef = module.ImportReference(ifaceDef);
            var objectCtor = new MethodReference(".ctor", voidRef, objectRef) { HasThis = true };

            var pluginType = new TypeDefinition(
                "SyntheticUserDirPlugin",
                "SyntheticTransformProvider",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed,
                objectRef);
            pluginType.Interfaces.Add(new InterfaceImplementation(ifaceRef));
            module.Types.Add(pluginType);

            var ctor = new MethodDefinition(
                ".ctor",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                voidRef);
            ILProcessor ctorIl = ctor.Body.GetILProcessor();
            ctorIl.Append(ctorIl.Create(OpCodes.Ldarg_0));
            ctorIl.Append(ctorIl.Create(OpCodes.Call, objectCtor));
            ctorIl.Append(ctorIl.Create(OpCodes.Ret));
            pluginType.Methods.Add(ctor);

            const MethodAttributes ifaceMethodAttrs =
                MethodAttributes.Public
                | MethodAttributes.Virtual
                | MethodAttributes.Final
                | MethodAttributes.HideBySig
                | MethodAttributes.NewSlot;

            var getId = new MethodDefinition("get_Id", ifaceMethodAttrs | MethodAttributes.SpecialName, stringRef);
            ILProcessor idIl = getId.Body.GetILProcessor();
            idIl.Append(idIl.Create(OpCodes.Ldstr, assemblyName));
            idIl.Append(idIl.Create(OpCodes.Ret));
            pluginType.Methods.Add(getId);
            pluginType.Properties.Add(new PropertyDefinition("Id", PropertyAttributes.None, stringRef) { GetMethod = getId });

            var getPriority = new MethodDefinition("get_Priority", ifaceMethodAttrs | MethodAttributes.SpecialName, int32Ref);
            ILProcessor prioIl = getPriority.Body.GetILProcessor();
            prioIl.Append(prioIl.Create(OpCodes.Ldc_I4_0));
            prioIl.Append(prioIl.Create(OpCodes.Ret));
            pluginType.Methods.Add(getPriority);
            pluginType.Properties.Add(new PropertyDefinition("Priority", PropertyAttributes.None, int32Ref) { GetMethod = getPriority });

            MethodDefinition tryTransformDef = ifaceDef.Methods.Single(static m => m.Name == "TryTransform");
            var tryTransform = new MethodDefinition(
                "TryTransform",
                ifaceMethodAttrs,
                module.ImportReference(tryTransformDef.ReturnType));
            foreach (ParameterDefinition param in tryTransformDef.Parameters)
            {
                tryTransform.Parameters.Add(new ParameterDefinition(
                    param.Name,
                    param.Attributes,
                    module.ImportReference(param.ParameterType)));
            }

            ILProcessor txIl = tryTransform.Body.GetILProcessor();
            txIl.Append(txIl.Create(OpCodes.Ldnull));
            txIl.Append(txIl.Create(OpCodes.Ret));
            pluginType.Methods.Add(tryTransform);

            pluginAsm.Write(dllPath);
        }
    }
}
