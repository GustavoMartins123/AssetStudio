#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Adapters;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class GameVariantAdapterTests
    {
        private static readonly byte[] EnvelopeMagic = "VPKG\0\x01\0\0"u8.ToArray();
        private static readonly byte[] KeyedMagic = "KMSK\0\x02\0\0"u8.ToArray();

        [Fact]
        public void StandardPlaintextUnityFiles_BypassRegisteredAdaptersCompletely()
        {
            var registry = new GameVariantAdapterRegistry();
            registry.Register(new CustomMagicEnvelopeAdapter("custom-envelope", "Custom Envelope", EnvelopeMagic, payloadOffset: 16));
            registry.Register(new KeyedHeaderMaskVariantAdapter("keyed-mask", "Keyed Mask", KeyedMagic, payloadOffset: 16));

            var realFixturePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            using (var fs = File.OpenRead(realFixturePath))
            {
                var transformed = registry.TryOpenStream(fs, realFixturePath, out var diag);
                Assert.Null(transformed);
                Assert.False(diag.Matched);
                Assert.True(diag.Succeeded);
            }

            // Even when bridged into DecryptionHelper, standard Unity loads and exports identically
            const string providerId = "TestVariantBridge_StandardUnity";
            var provider = registry.CreateStreamTransformProvider(providerId);
            DecryptionHelper.RegisterProvider(provider);
            try
            {
                using var am = new AssetsManager();
                am.LoadFiles(realFixturePath);
                var sf = Assert.Single(am.assetsFileList);
                Assert.NotEmpty(sf.Objects);
            }
            finally
            {
                DecryptionHelper.UnregisterProvider(providerId);
            }
        }

        [Fact]
        public void CustomMagicEnvelopeAdapter_LoadsAndExportsViaAssetsManager()
        {
            var innerSf = SyntheticSerializedFile.BuildTextAssets([(12L, "variant_note", "decoded via envelope adapter")], out _);
            var wrapped = new byte[16 + innerSf.Length];
            EnvelopeMagic.CopyTo(wrapped, 0);
            innerSf.CopyTo(wrapped, 16);

            var registry = new GameVariantAdapterRegistry();
            registry.Register(new CustomMagicEnvelopeAdapter(
                id: "envelope-v1",
                displayName: "Generic Envelope v1",
                magic: EnvelopeMagic,
                payloadOffset: 16,
                adapterVersion: "1.2.0",
                supportedVersions: new AdapterVersionRange("2021.3", "6000.5"),
                requiredVersionByte: 0x01,
                versionByteOffset: 5));

            GameVariantAdapterDiagnostic? lastDiag = null;
            const string providerId = "TestVariantBridge_Envelope";
            DecryptionHelper.RegisterProvider(registry.CreateStreamTransformProvider(providerId, onDiagnostic: d => lastDiag = d));
            var tempDir = Directory.CreateTempSubdirectory("as_adapter_env_");
            try
            {
                var filePath = Path.Combine(tempDir.FullName, "wrapped.vpkg");
                File.WriteAllBytes(filePath, wrapped);

                using var am = new AssetsManager();
                am.LoadFiles(filePath);
                var sf = Assert.Single(am.assetsFileList);
                var text = Assert.Single(sf.Objects.OfType<TextAsset>());
                Assert.Equal("variant_note", text.m_Name);
                Assert.Equal("decoded via envelope adapter", Encoding.UTF8.GetString(text.m_Script));
                Assert.NotNull(lastDiag);
                Assert.True(lastDiag!.Matched);
                Assert.True(lastDiag.Succeeded);
                Assert.Equal("envelope-v1", lastDiag.AdapterId);
            }
            finally
            {
                DecryptionHelper.UnregisterProvider(providerId);
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void KeyedHeaderMaskAdapter_DecryptsEndToEndAndStrictlyRedactsSecretsFromAllDiagnostics()
        {
            const string secretPassphrase = "UltraSecretUserPassphrase_998123";
            const string secretToken = "Tok_Sensitive_774411";
            var secrets = new GameVariantSecretContext
            {
                KeyUtf8 = secretPassphrase,
                Token = secretToken
            };
            Assert.Equal("[REDACTED]", secrets.ToString());

            var innerSf = SyntheticSerializedFile.BuildTextAssets([(77L, "masked_doc", "masked content ok")], out _);
            byte[] mask = KeyedHeaderMaskVariantAdapter.DeriveHeaderMask(Encoding.UTF8.GetBytes(secretPassphrase), 128);
            var wrapped = new byte[16 + innerSf.Length];
            KeyedMagic.CopyTo(wrapped, 0);
            innerSf.CopyTo(wrapped, 16);
            int maskLen = Math.Min(mask.Length, innerSf.Length);
            for (int i = 0; i < maskLen; i++)
            {
                wrapped[16 + i] ^= mask[i];
            }

            var registry = new GameVariantAdapterRegistry();
            registry.Register(new KeyedHeaderMaskVariantAdapter("keyed-header-v1", "Keyed Header Mask", KeyedMagic, payloadOffset: 16, maskedHeaderLength: 128));

            // 1) Valid key opens cleanly, fingerprint contains NO raw secret, diagnostics contain NO raw secret
            using (var ms = new MemoryStream(wrapped))
            {
                using var stream = registry.TryOpenStream(ms, "masked.kmsk", out var okDiag, secrets);
                Assert.NotNull(stream);
                Assert.True(okDiag.Succeeded);
                Assert.IsAssignableFrom<IDecryptionFingerprintSource>(stream);
                string fp = ((IDecryptionFingerprintSource)stream!).GetFingerprint();
                AssertNoSecretLeaked(fp, secrets);
                AssertNoSecretLeaked(JsonSerializer.Serialize(okDiag), secrets);
            }

            // 2) Wrong key produces explicit redacted error diagnostic without leaking user secret
            var wrongSecrets = new GameVariantSecretContext { KeyUtf8 = "WrongKey_SecretValue_554433", Token = "WrongToken_112233" };
            using (var ms = new MemoryStream(wrapped))
            {
                var ex = Assert.Throws<GameVariantAdapterException>(() => registry.TryOpenStream(ms, "masked.kmsk", out _, wrongSecrets));
                AssertNoSecretLeaked(ex.Message, wrongSecrets);
                Assert.Contains("not a valid Unity", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            // 3) Direct redactor scrubs raw UTF-8, hex, base64, and key=value patterns
            string rawHex = Convert.ToHexString(Encoding.UTF8.GetBytes(secretPassphrase));
            string rawB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(secretPassphrase));
            string leakyMessage = $"Failed with key={secretPassphrase} hex={rawHex} b64={rawB64} token={secretToken}";
            string scrubbed = GameVariantSecretRedactor.Redact(leakyMessage, secrets);
            AssertNoSecretLeaked(scrubbed, secrets);
            Assert.Contains("[REDACTED]", scrubbed, StringComparison.Ordinal);

            // 4) Full AssetsManager load via DecryptionHelper bridge
            const string providerId = "TestVariantBridge_KeyedMask";
            DecryptionHelper.RegisterProvider(registry.CreateStreamTransformProvider(providerId, secretsProvider: () => secrets));
            var tempDir = Directory.CreateTempSubdirectory("as_adapter_keyed_");
            try
            {
                var filePath = Path.Combine(tempDir.FullName, "masked.kmsk");
                File.WriteAllBytes(filePath, wrapped);
                using var am = new AssetsManager();
                am.LoadFiles(filePath);
                var text = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                Assert.Equal("masked content ok", Encoding.UTF8.GetString(text.m_Script));
            }
            finally
            {
                DecryptionHelper.UnregisterProvider(providerId);
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void AdapterRegistry_DetectsAmbiguousMatchesAndEnforcesVersionConstraints()
        {
            var registry = new GameVariantAdapterRegistry();
            registry.Register(new CustomMagicEnvelopeAdapter("dup-a", "Dup A", EnvelopeMagic, 16, priority: 100, supportedVersions: new AdapterVersionRange("2020.3", "2022.3")));
            registry.Register(new CustomMagicEnvelopeAdapter("dup-b", "Dup B", EnvelopeMagic, 16, priority: 100));

            var innerSf = SyntheticSerializedFile.BuildTextAssets([(1L, "n", "v")], out _);
            var wrapped = new byte[16 + innerSf.Length];
            EnvelopeMagic.CopyTo(wrapped, 0);
            innerSf.CopyTo(wrapped, 16);

            // Ambiguous equal-priority match throws AmbiguousGameVariantAdapterException naming both IDs
            using (var ms = new MemoryStream(wrapped))
            {
                var ambEx = Assert.Throws<AmbiguousGameVariantAdapterException>(() => registry.TryOpenStream(ms, "amb.vpkg", out _));
                Assert.Contains("dup-a", ambEx.MatchingAdapterIds);
                Assert.Contains("dup-b", ambEx.MatchingAdapterIds);
            }

            // Explicit adapter ID resolves ambiguity, and version range rejects out-of-range engine version
            using (var ms = new MemoryStream(wrapped))
            {
                var verEx = Assert.Throws<GameVariantAdapterException>(() =>
                    registry.TryOpenStream(ms, "amb.vpkg", out _, explicitAdapterId: "dup-a", declaredEngineVersion: "6000.5.10f1"));
                Assert.Contains("does not support engine version", verEx.Message, StringComparison.OrdinalIgnoreCase);
            }

            using (var ms = new MemoryStream(wrapped))
            {
                using var ok = registry.TryOpenStream(ms, "amb.vpkg", out var diag, explicitAdapterId: "dup-a", declaredEngineVersion: "2022.3.42f1");
                Assert.NotNull(ok);
                Assert.True(diag.Succeeded);
            }
        }

        private static void AssertNoSecretLeaked(string text, GameVariantSecretContext secrets)
        {
            foreach (var secret in secrets.EnumerateSensitiveValues())
            {
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
