#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class KeyCaptureDirectProbeTests
    {
        private const string SampleGameName = "Sample Game";

        [Theory]
        [InlineData(16, true)]
        [InlineData(32, true)]
        [InlineData(32, false)]
        public void DirectProbe_AesCbc_ZeroIv_RecoversAndDecryptsWithoutDumps(int keySize, bool pkcs7Padding)
        {
            var random = new Random(1001 + keySize + (pkcs7Padding ? 1 : 0));
            byte[] key = RandomBytes(random, keySize);
            byte[] zeroIv = new byte[16];
            byte[] plainA = RuntimeGameCaptureTests.BuildBundle(2800, pkcs7Padding ? 1 : 16, seed: 101);
            byte[] plainB = RuntimeGameCaptureTests.BuildBundle(6400, pkcs7Padding ? 1 : 16, seed: 102);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "chunk_a.bundle");
                string pathB = Path.Combine(bundleDir, "chunk_b.bundle");
                File.WriteAllBytes(pathA, RuntimeGameCaptureTests.EncryptAes(plainA, key, zeroIv, Array.Empty<byte>(), CipherMode.CBC, pkcs7Padding, ivPrefix: false));
                File.WriteAllBytes(pathB, RuntimeGameCaptureTests.EncryptAes(plainB, key, zeroIv, Array.Empty<byte>(), CipherMode.CBC, pkcs7Padding, ivPrefix: false));
                string[] files = { pathA, pathB };

                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(RandomBytes(random, 32)).AddArray(key);

                (List<CapturedKey> keys, List<byte[]> ivs) = ScanDirectWithoutDumps(image.ToArray(), files);
                CapturedKey captured = Assert.Single(keys, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                Assert.Equal(CapturedCipherKind.Aes, captured.Kind);
                Assert.Equal(CapturedCipherMode.Cbc, captured.Mode);
                Assert.Equal(pkcs7Padding, captured.Padding);

                Assert.True(RuntimeCipherRecovery.TryRecoverDirect(captured, files, ivs, out CapturedCipher? cipher));
                Assert.NotNull(cipher);
                Assert.False(cipher!.IvFromStreamPrefix);
                Assert.Equal(pkcs7Padding, cipher.Key.Padding);
                Assert.True(RuntimeCipherRecovery.IsMaskConfirmed(cipher));
                Assert.Equal(2, RuntimeCipherRecovery.ValidateOnFiles(cipher, files, out int checkedCount));
                Assert.Equal(2, checkedCount);

                AssertProfileDecryptsBundles(GameCaptureTarget.TryResolve(pathA)!, cipher, (pathA, plainA), (pathB, plainB));
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public void DirectProbe_Aes256Cbc_StreamPrefixIv_RecoversAndDecryptsWithoutDumps()
        {
            var random = new Random(1101);
            byte[] key = RandomBytes(random, 32);
            byte[] ivA = RandomBytes(random, 16);
            byte[] ivB = RandomBytes(random, 16);
            byte[] plainA = RuntimeGameCaptureTests.BuildBundle(2800, alignment: 1, seed: 111);
            byte[] plainB = RuntimeGameCaptureTests.BuildBundle(6400, alignment: 1, seed: 112);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "prefix_a.bundle");
                string pathB = Path.Combine(bundleDir, "prefix_b.bundle");
                File.WriteAllBytes(pathA, RuntimeGameCaptureTests.EncryptAes(plainA, key, ivA, Array.Empty<byte>(), CipherMode.CBC, padding: true, ivPrefix: true));
                File.WriteAllBytes(pathB, RuntimeGameCaptureTests.EncryptAes(plainB, key, ivB, Array.Empty<byte>(), CipherMode.CBC, padding: true, ivPrefix: true));
                string[] files = { pathA, pathB };

                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddString(Convert.ToHexString(key));

                (List<CapturedKey> keys, List<byte[]> ivs) = ScanDirectWithoutDumps(image.ToArray(), files);
                CapturedKey captured = Assert.Single(keys, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                Assert.Equal(CapturedCipherKind.Aes, captured.Kind);
                Assert.Equal(CapturedCipherMode.Cbc, captured.Mode);

                Assert.True(RuntimeCipherRecovery.TryRecoverDirect(captured, files, ivs, out CapturedCipher? cipher));
                Assert.NotNull(cipher);
                Assert.True(cipher!.IvFromStreamPrefix);
                Assert.True(cipher.Key.Padding);
                AssertProfileDecryptsBundles(GameCaptureTarget.TryResolve(pathA)!, cipher, (pathA, plainA), (pathB, plainB));
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DirectProbe_Aes256Cbc_FixedNonZeroIvInSeparateRegion_RecoversWithoutDumps(bool pkcs7Padding)
        {
            var random = new Random(1201 + (pkcs7Padding ? 1 : 0));
            byte[] key = RandomBytes(random, 32);
            byte[] fixedIv = RandomBytes(random, 16);
            byte[] plainA = RuntimeGameCaptureTests.BuildBundle(2800, pkcs7Padding ? 1 : 16, seed: 121);
            byte[] plainB = RuntimeGameCaptureTests.BuildBundle(6400, pkcs7Padding ? 1 : 16, seed: 122);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "fixed_iv_a.bundle");
                string pathB = Path.Combine(bundleDir, "fixed_iv_b.bundle");
                File.WriteAllBytes(pathA, RuntimeGameCaptureTests.EncryptAes(plainA, key, fixedIv, Array.Empty<byte>(), CipherMode.CBC, pkcs7Padding, ivPrefix: false));
                File.WriteAllBytes(pathB, RuntimeGameCaptureTests.EncryptAes(plainB, key, fixedIv, Array.Empty<byte>(), CipherMode.CBC, pkcs7Padding, ivPrefix: false));
                string[] files = { pathA, pathB };

                // Simulate two completely separate memory chunks: chunk 1 holds only the key, chunk 2 holds only the IV.
                var keyChunk = new RuntimeGameCaptureTests.ManagedImage(random);
                keyChunk.AddArray(key);
                var ivChunk = new RuntimeGameCaptureTests.ManagedImage(random);
                ivChunk.AddArray(fixedIv);

                List<FileTail> tails = KeyValidationContext.LoadTails(files);
                List<FileHeadSample> heads = KeyValidationContext.LoadFileHeads(files);
                KeyValidationContext context = KeyValidationContext.Create(tails, files, dumps: null, heads);

                var foundKeys = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
                var foundDumps = new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal);
                var foundIvs = new Dictionary<string, byte[]>(StringComparer.Ordinal);

                GameMemoryCapture.ScanBuffer(keyChunk.ToArray(), context, maxDumpBytes: 0, foundKeys, foundDumps, foundIvs);
                GameMemoryCapture.ScanBuffer(ivChunk.ToArray(), context, maxDumpBytes: 0, foundKeys, foundDumps, foundIvs);

                Assert.Empty(foundDumps);
                CapturedKey captured = Assert.Single(foundKeys.Values, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                Assert.Contains(foundIvs.Values, iv => iv.AsSpan().SequenceEqual(fixedIv));

                Assert.True(RuntimeCipherRecovery.TryRecoverDirect(captured, files, foundIvs.Values.ToArray(), out CapturedCipher? cipher));
                Assert.NotNull(cipher);
                Assert.False(cipher!.IvFromStreamPrefix);
                Assert.Equal(fixedIv, cipher.FixedIv);
                Assert.Equal(pkcs7Padding, cipher.Key.Padding);
                AssertProfileDecryptsBundles(GameCaptureTarget.TryResolve(pathA)!, cipher, (pathA, plainA), (pathB, plainB));
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Theory]
        [InlineData("zero-iv", 0u, false)]
        [InlineData("prefix-iv", 0u, false)]
        [InlineData("prefix-iv", 1u, true)]
        [InlineData("fixed-iv", 1u, false)]
        public void DirectProbe_Aes128Ctr_NonBlockAligned_RecoversAndDecryptsWithoutDumps(string ivMode, uint counterStart, bool littleEndian)
        {
            var random = new Random(1301 + ivMode.Length + (int)counterStart * 7 + (littleEndian ? 13 : 0));
            byte[] key = RandomBytes(random, 16);
            byte[] ivA = ivMode == "zero-iv" ? new byte[16] : RandomBytes(random, 16);
            byte[] ivB = ivMode == "prefix-iv" ? RandomBytes(random, 16) : ivA;
            bool ivPrefix = ivMode == "prefix-iv";

            byte[] plainA = BuildBundleWithRemainder(2800, remainder: 5, seed: 131);
            byte[] plainB = BuildBundleWithRemainder(6400, remainder: 11, seed: 132);
            Assert.NotEqual(0, plainA.Length % 16);
            Assert.NotEqual(0, plainB.Length % 16);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "ctr_a.bundle");
                string pathB = Path.Combine(bundleDir, "ctr_b.bundle");
                File.WriteAllBytes(pathA, EncryptAesCtr(plainA, key, ivA, counterStart, littleEndian, ivPrefix));
                File.WriteAllBytes(pathB, EncryptAesCtr(plainB, key, ivB, counterStart, littleEndian, ivPrefix));
                string[] files = { pathA, pathB };

                // Non-16-aligned files yield zero PKCS7 tails, yet FileHeadSamples includes them.
                Assert.Empty(KeyValidationContext.LoadTails(files));
                Assert.Equal(2, KeyValidationContext.LoadFileHeads(files).Count);

                // Place the key BEFORE the IV in memory to verify pass-1 IV collection makes nearby IVs available.
                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(key);
                if (ivMode == "fixed-iv")
                {
                    image.AddArray(ivA);
                }

                (List<CapturedKey> keys, List<byte[]> ivs) = ScanDirectWithoutDumps(image.ToArray(), files);
                CapturedKey captured = Assert.Single(keys, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                Assert.Equal(CapturedCipherKind.Aes, captured.Kind);
                Assert.Equal(CapturedCipherMode.Ctr, captured.Mode);
                Assert.False(captured.Padding);
                Assert.Equal(counterStart, captured.CounterStart);
                Assert.Equal(littleEndian, captured.CounterLittleEndian);

                Assert.True(RuntimeCipherRecovery.TryRecoverDirect(captured, files, ivs, out CapturedCipher? cipher));
                Assert.NotNull(cipher);
                Assert.Equal(ivPrefix, cipher!.IvFromStreamPrefix);
                if (!ivPrefix)
                {
                    Assert.Equal(ivA, cipher.FixedIv);
                }

                AssertProfileDecryptsBundles(GameCaptureTarget.TryResolve(pathA)!, cipher, (pathA, plainA), (pathB, plainB));
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DirectProbe_Aes256Ecb_RecoversAndDecryptsWithoutDumps(bool pkcs7Padding)
        {
            var random = new Random(1401 + (pkcs7Padding ? 1 : 0));
            byte[] key = RandomBytes(random, 32);
            byte[] plainA = RuntimeGameCaptureTests.BuildBundle(2800, pkcs7Padding ? 1 : 16, seed: 141);
            byte[] plainB = RuntimeGameCaptureTests.BuildBundle(6400, pkcs7Padding ? 1 : 16, seed: 142);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "ecb_a.bundle");
                string pathB = Path.Combine(bundleDir, "ecb_b.bundle");
                File.WriteAllBytes(pathA, RuntimeGameCaptureTests.EncryptAes(plainA, key, new byte[16], Array.Empty<byte>(), CipherMode.ECB, pkcs7Padding, ivPrefix: false));
                File.WriteAllBytes(pathB, RuntimeGameCaptureTests.EncryptAes(plainB, key, new byte[16], Array.Empty<byte>(), CipherMode.ECB, pkcs7Padding, ivPrefix: false));
                string[] files = { pathA, pathB };

                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddString(Convert.ToBase64String(key));

                (List<CapturedKey> keys, List<byte[]> ivs) = ScanDirectWithoutDumps(image.ToArray(), files);
                CapturedKey captured = Assert.Single(keys, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                Assert.Equal(CapturedCipherKind.Aes, captured.Kind);
                Assert.Equal(CapturedCipherMode.Ecb, captured.Mode);
                Assert.Equal(pkcs7Padding, captured.Padding);

                Assert.True(RuntimeCipherRecovery.TryRecoverDirect(captured, files, ivs, out CapturedCipher? cipher));
                Assert.NotNull(cipher);
                Assert.False(cipher!.IvFromStreamPrefix);
                AssertProfileDecryptsBundles(GameCaptureTarget.TryResolve(pathA)!, cipher, (pathA, plainA), (pathB, plainB));
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Theory]
        [InlineData("zero-nonce", 0u)]
        [InlineData("zero-nonce", 1u)]
        [InlineData("prefix-nonce", 0u)]
        [InlineData("prefix-nonce", 1u)]
        [InlineData("fixed-nonce-array", 1u)]
        [InlineData("fixed-nonce-hex", 0u)]
        public void DirectProbe_ChaCha20_NonBlockAligned_RecoversAndDecryptsWithoutDumps(string nonceMode, uint counterStart)
        {
            var random = new Random(1501 + nonceMode.Length + (int)counterStart * 17);
            byte[] key = RandomBytes(random, 32);
            byte[] nonceA = nonceMode == "zero-nonce" ? new byte[12] : RandomBytes(random, 12);
            byte[] nonceB = nonceMode == "prefix-nonce" ? RandomBytes(random, 12) : nonceA;
            bool noncePrefix = nonceMode == "prefix-nonce";

            byte[] plainA = BuildBundleWithRemainder(2800, remainder: 7, seed: 151);
            byte[] plainB = BuildBundleWithRemainder(6400, remainder: 3, seed: 152);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "chacha_a.bundle");
                string pathB = Path.Combine(bundleDir, "chacha_b.bundle");
                File.WriteAllBytes(pathA, EncryptChaCha20(plainA, key, nonceA, counterStart, noncePrefix));
                File.WriteAllBytes(pathB, EncryptChaCha20(plainB, key, nonceB, counterStart, noncePrefix));
                string[] files = { pathA, pathB };

                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(key);
                if (nonceMode == "fixed-nonce-array")
                {
                    image.AddArray(nonceA);
                }
                else if (nonceMode == "fixed-nonce-hex")
                {
                    image.AddString(Convert.ToHexString(nonceA));
                }

                (List<CapturedKey> keys, List<byte[]> ivs) = ScanDirectWithoutDumps(image.ToArray(), files);
                CapturedKey captured = Assert.Single(keys, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                Assert.Equal(CapturedCipherKind.ChaCha20, captured.Kind);
                Assert.Equal(CapturedCipherMode.Stream, captured.Mode);
                Assert.Equal(counterStart, captured.CounterStart);

                Assert.True(RuntimeCipherRecovery.TryRecoverDirect(captured, files, ivs, out CapturedCipher? cipher));
                Assert.NotNull(cipher);
                Assert.Equal(noncePrefix, cipher!.IvFromStreamPrefix);
                Assert.Equal(counterStart, cipher.Key.CounterStart);
                if (!noncePrefix)
                {
                    Assert.Equal(nonceA, cipher.FixedIv);
                }

                DecryptionProfile profile = AssertProfileDecryptsBundles(GameCaptureTarget.TryResolve(pathA)!, cipher, (pathA, plainA), (pathB, plainB));
                Assert.Equal("chacha20", profile.Algorithm);
                Assert.Equal(counterStart, profile.CounterStart);
                if (noncePrefix)
                {
                    Assert.True(profile.IvFromStreamPrefix);
                }
                else
                {
                    Assert.Equal(Convert.ToHexString(nonceA), profile.NonceHex);
                }
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DirectProbe_Rijndael256Cbc_RecoversAndDecryptsWithoutDumps(bool ivPrefix)
        {
            var random = new Random(1601 + (ivPrefix ? 1 : 0));
            byte[] key = RandomBytes(random, 32);
            byte[] ivA = ivPrefix ? RandomBytes(random, 32) : new byte[32];
            byte[] ivB = ivPrefix ? RandomBytes(random, 32) : new byte[32];
            byte[] plainA = RuntimeGameCaptureTests.BuildBundle(2800, alignment: 1, seed: 161);
            byte[] plainB = RuntimeGameCaptureTests.BuildBundle(6400, alignment: 1, seed: 162);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "rij_a.bundle");
                string pathB = Path.Combine(bundleDir, "rij_b.bundle");
                File.WriteAllBytes(pathA, EncryptRijndael256Cbc(plainA, key, ivA, ivPrefix));
                File.WriteAllBytes(pathB, EncryptRijndael256Cbc(plainB, key, ivB, ivPrefix));
                string[] files = { pathA, pathB };

                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(key);

                (List<CapturedKey> keys, List<byte[]> ivs) = ScanDirectWithoutDumps(image.ToArray(), files);
                CapturedKey captured = Assert.Single(keys, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                Assert.Equal(CapturedCipherKind.Rijndael256, captured.Kind);
                Assert.Equal(CapturedCipherMode.Cbc, captured.Mode);
                Assert.True(captured.Padding);

                Assert.True(RuntimeCipherRecovery.TryRecoverDirect(captured, files, ivs, out CapturedCipher? cipher));
                Assert.NotNull(cipher);
                Assert.Equal(ivPrefix, cipher!.IvFromStreamPrefix);
                AssertProfileDecryptsBundles(GameCaptureTarget.TryResolve(pathA)!, cipher, (pathA, plainA), (pathB, plainB));
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Theory]
        [InlineData("array-16", 16)]
        [InlineData("array-11", 11)]
        [InlineData("string-ascii-13", 13)]
        [InlineData("string-hex-20", 20)]
        public void DirectProbe_RepeatingXorKey_RecoversAndDecryptsWithoutDumps(string storageMode, int keyLength)
        {
            var random = new Random(1701 + keyLength + storageMode.Length);
            byte[] key = storageMode == "string-ascii-13"
                ? Encoding.ASCII.GetBytes("SampleXorKey!")
                : RandomBytes(random, keyLength);
            Assert.Equal(keyLength, key.Length);

            byte[] plainA = BuildBundleWithRemainder(2800, remainder: 9, seed: 171);
            byte[] plainB = BuildBundleWithRemainder(6400, remainder: 13, seed: 172);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "xor_a.bundle");
                string pathB = Path.Combine(bundleDir, "xor_b.bundle");
                File.WriteAllBytes(pathA, EncryptRepeatingXor(plainA, key));
                File.WriteAllBytes(pathB, EncryptRepeatingXor(plainB, key));
                string[] files = { pathA, pathB };

                var image = new RuntimeGameCaptureTests.ManagedImage(random);
                image.AddArray(new byte[16]); // All-zero buffer must never false-match XOR
                if (storageMode.StartsWith("array-", StringComparison.Ordinal))
                {
                    image.AddArray(key);
                }
                else if (storageMode == "string-ascii-13")
                {
                    image.AddString(Encoding.ASCII.GetString(key));
                }
                else
                {
                    image.AddString(Convert.ToHexString(key));
                }

                (List<CapturedKey> keys, List<byte[]> ivs) = ScanDirectWithoutDumps(image.ToArray(), files);
                CapturedKey captured = Assert.Single(keys, candidate => candidate.Key.AsSpan().SequenceEqual(key));
                Assert.Equal(CapturedCipherKind.Xor, captured.Kind);
                Assert.Equal(CapturedCipherMode.Stream, captured.Mode);
                Assert.False(captured.Padding);

                Assert.True(RuntimeCipherRecovery.TryRecoverDirect(captured, files, ivs, out CapturedCipher? cipher));
                Assert.NotNull(cipher);
                DecryptionProfile profile = AssertProfileDecryptsBundles(GameCaptureTarget.TryResolve(pathA)!, cipher!, (pathA, plainA), (pathB, plainB));
                Assert.Equal("xor", profile.Algorithm);
                Assert.Equal(Convert.ToHexString(key), profile.XorKeyHex);
                Assert.Null(profile.KeyHex);
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task GameKeyCapture_RunAsync_SucceedsOnFirstScan_WithEmptyDumps_AndValidProfile()
        {
            var random = new Random(1801);
            byte[] key = RandomBytes(random, 32);
            byte[] fixedIv = RandomBytes(random, 16);
            byte[] plainA = RuntimeGameCaptureTests.BuildBundle(2800, alignment: 1, seed: 181);
            byte[] plainB = RuntimeGameCaptureTests.BuildBundle(6400, alignment: 1, seed: 182);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "direct_a.bundle");
                string pathB = Path.Combine(bundleDir, "direct_b.bundle");
                File.WriteAllBytes(pathA, RuntimeGameCaptureTests.EncryptAes(plainA, key, fixedIv, Array.Empty<byte>(), CipherMode.CBC, padding: true, ivPrefix: false));
                File.WriteAllBytes(pathB, RuntimeGameCaptureTests.EncryptAes(plainB, key, fixedIv, Array.Empty<byte>(), CipherMode.CBC, padding: true, ivPrefix: false));

                GameCaptureTarget target = GameCaptureTarget.TryResolve(pathA)!;
                Assert.NotNull(target);

                int scanCount = 0;
                var progressMessages = new List<string>();
                var liveProcess = new[] { new CapturedProcessInfo(51001, SampleGameName, target.ExecutablePath, 96_000_000) };

                using var runtime = new FakeDirectProbeRuntime(
                    liveProcess,
                    scan: (_, validation, _) =>
                    {
                        scanCount++;
                        Assert.NotEmpty(validation.FileHeadSamples);
                        return new GameMemoryScanResult(
                            new[] { new CapturedKey(key, CapturedCipherKind.Aes, CapturedCipherMode.Cbc, padding: true) },
                            Array.Empty<PlaintextBundleDump>(),
                            new[] { fixedIv });
                    });

                GameCaptureResult result = await GameKeyCapture.RunAsync(
                    target,
                    new SyncProgress<GameCaptureProgress>(p => progressMessages.Add(p.Message)),
                    TimeSpan.FromSeconds(10),
                    CancellationToken.None,
                    runtime);

                Assert.Equal(GameCaptureStatus.Succeeded, result.Status);
                Assert.Equal(1, scanCount);
                Assert.True(result.ValidatedFiles >= 2);
                Assert.NotNull(result.Profile);
                Assert.True(result.Profile!.Validate(out string? error), error);
                Assert.True(DecryptionHelper.TryTestProfileOnFile(result.Profile, pathA, out string? summaryA));
                Assert.NotNull(summaryA);
                Assert.True(DecryptionHelper.TryTestProfileOnFile(result.Profile, pathB, out string? summaryB));
                Assert.NotNull(summaryB);
                Assert.Contains(progressMessages, m => m.Contains("Testing directly against encrypted bundles", StringComparison.Ordinal));
                Assert.True(runtime.Closed);
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task GameKeyCapture_RunAsync_MemoryScanWithNoDumps_RecoversChaCha20WithSeparateNonceAcrossScans()
        {
            var random = new Random(1901);
            byte[] key = RandomBytes(random, 32);
            byte[] nonce = RandomBytes(random, 12);
            byte[] plainA = BuildBundleWithRemainder(2800, remainder: 5, seed: 191);
            byte[] plainB = BuildBundleWithRemainder(6400, remainder: 9, seed: 192);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "stream_a.bundle");
                string pathB = Path.Combine(bundleDir, "stream_b.bundle");
                File.WriteAllBytes(pathA, EncryptChaCha20(plainA, key, nonce, counterStart: 1u, noncePrefix: false));
                File.WriteAllBytes(pathB, EncryptChaCha20(plainB, key, nonce, counterStart: 1u, noncePrefix: false));

                GameCaptureTarget target = GameCaptureTarget.TryResolve(pathA)!;
                Assert.NotNull(target);

                var chunkA = new RuntimeGameCaptureTests.ManagedImage(random);
                chunkA.AddArray(key);
                var chunkB = new RuntimeGameCaptureTests.ManagedImage(random);
                chunkB.AddArray(nonce);

                byte[] memA = chunkA.ToArray();
                byte[] memB = chunkB.ToArray();

                int scanCount = 0;
                var liveProcess = new[] { new CapturedProcessInfo(52001, SampleGameName, target.ExecutablePath, 96_000_000) };

                using var runtime = new FakeDirectProbeRuntime(
                    liveProcess,
                    scan: (_, validation, _) =>
                    {
                        scanCount++;
                        var foundKeys = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
                        var foundDumps = new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal);
                        var foundIvs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                        GameMemoryCapture.ScanBuffer(memA, validation, maxDumpBytes: 0, foundKeys, foundDumps, foundIvs);
                        GameMemoryCapture.ScanBuffer(memB, validation, maxDumpBytes: 0, foundKeys, foundDumps, foundIvs);
                        return new GameMemoryScanResult(foundKeys.Values.ToArray(), foundDumps.Values.ToArray(), foundIvs.Values.ToArray());
                    });

                GameCaptureResult result = await GameKeyCapture.RunAsync(
                    target,
                    progress: null,
                    TimeSpan.FromSeconds(10),
                    CancellationToken.None,
                    runtime);

                Assert.Equal(GameCaptureStatus.Succeeded, result.Status);
                Assert.Equal(2, scanCount); // Scan 1 discovers nonce in chunkB; Scan 2 matches key in chunkA via context.CandidateIvs
                Assert.Equal(2, result.ValidatedFiles);
                Assert.NotNull(result.Profile);
                Assert.Equal("chacha20", result.Profile!.Algorithm);
                Assert.Equal(Convert.ToHexString(nonce), result.Profile.NonceHex);
                Assert.Equal(1u, result.Profile.CounterStart);
                Assert.True(DecryptionHelper.TryTestProfileOnFile(result.Profile, pathA, out _));
                Assert.True(DecryptionHelper.TryTestProfileOnFile(result.Profile, pathB, out _));
                Assert.True(runtime.Closed);
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task GameKeyCapture_RunAsync_ReturnsUnconfirmedKey_WhenCandidateKeyCannotDecryptDirectlyBeforeTimeout()
        {
            var random = new Random(2001);
            byte[] key = RandomBytes(random, 32);
            byte[] unknownIv = RandomBytes(random, 16);
            byte[] plainA = RuntimeGameCaptureTests.BuildBundle(2800, alignment: 1, seed: 201);

            string root = RuntimeGameCaptureTests.CreateTempDirectory();
            try
            {
                string bundleDir = RuntimeGameCaptureTests.CreateGameLayout(root);
                string pathA = Path.Combine(bundleDir, "unknown_iv.bundle");
                File.WriteAllBytes(pathA, RuntimeGameCaptureTests.EncryptAes(plainA, key, unknownIv, Array.Empty<byte>(), CipherMode.CBC, padding: true, ivPrefix: false));

                GameCaptureTarget target = GameCaptureTarget.TryResolve(pathA)!;
                var liveProcess = new[] { new CapturedProcessInfo(53001, SampleGameName, target.ExecutablePath, 96_000_000) };
                using var runtime = new FakeDirectProbeRuntime(
                    liveProcess,
                    scan: (_, _, _) => new GameMemoryScanResult(
                        new[] { new CapturedKey(key, CapturedCipherKind.Aes, CapturedCipherMode.Cbc, padding: true) },
                        Array.Empty<PlaintextBundleDump>(),
                        Array.Empty<byte[]>()));

                GameCaptureResult result = await GameKeyCapture.RunAsync(
                    target,
                    progress: null,
                    TimeSpan.FromMilliseconds(80),
                    CancellationToken.None,
                    runtime);

                Assert.Equal(GameCaptureStatus.UnconfirmedKey, result.Status);
                Assert.Null(result.Profile);
                Assert.Contains("none could decrypt the encrypted bundles directly", result.Message, StringComparison.Ordinal);
                Assert.True(runtime.Closed);
            }
            finally
            {
                RuntimeGameCaptureTests.TryDeleteDirectory(root);
            }
        }

        private static (List<CapturedKey> Keys, List<byte[]> Ivs) ScanDirectWithoutDumps(byte[] image, string[] files)
        {
            List<FileTail> tails = KeyValidationContext.LoadTails(files);
            List<FileHeadSample> heads = KeyValidationContext.LoadFileHeads(files);
            KeyValidationContext context = KeyValidationContext.Create(tails, files, dumps: null, heads);
            var keys = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
            var dumps = new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal);
            var ivs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            GameMemoryCapture.ScanBuffer(image, context, maxDumpBytes: 0, keys, dumps, ivs);
            Assert.Empty(dumps);
            return (keys.Values.ToList(), ivs.Values.ToList());
        }

        private static DecryptionProfile AssertProfileDecryptsBundles(
            GameCaptureTarget target,
            CapturedCipher cipher,
            params (string Path, byte[] ExpectedPlain)[] bundles)
        {
            DecryptionProfile profile = GameKeyCapture.BuildProfile(target, cipher);
            Assert.True(profile.Validate(out string? error), error);

            string? registeredId = null;
            try
            {
                DecryptionHelper.RegisterProfile(profile);
                registeredId = profile.Id;

                foreach ((string path, byte[] expectedPlain) in bundles)
                {
                    Assert.True(DecryptionHelper.TryTestProfileOnFile(profile, path, out string? summary));
                    Assert.NotNull(summary);

                    using var raw = File.OpenRead(path);
                    using Stream? decoded = DecryptionHelper.CheckAndDecryptStream(raw, path, out string? providerId, out _);
                    Assert.Equal("DeclarativeProfile", providerId);
                    Assert.NotNull(decoded);
                    using var copy = new MemoryStream();
                    decoded!.CopyTo(copy);
                    Assert.Equal(expectedPlain, copy.ToArray());
                }
            }
            finally
            {
                if (registeredId != null)
                {
                    DecryptionHelper.RemoveProfile(registeredId);
                }
            }

            return profile;
        }

        private static byte[] RandomBytes(Random random, int length)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            if (bytes.All(static b => b == 0))
            {
                bytes[0] = 1;
            }

            return bytes;
        }

        private static byte[] BuildBundleWithRemainder(int startLength, int remainder, int seed)
        {
            for (int length = startLength; length < startLength + 128; length++)
            {
                byte[] bundle = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-direct-" + seed, length, seed);
                if (bundle.Length % 16 == remainder)
                {
                    return bundle;
                }
            }

            throw new InvalidOperationException($"Could not construct a bundle with length % 16 == {remainder}.");
        }

        private static byte[] EncryptAesCtr(byte[] plain, byte[] key, byte[] iv, uint counterStart, bool littleEndian, bool ivPrefix)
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
                    output[offset + i] = (byte)(plain[offset + i] ^ keystream[i]);
                }
            }

            return ivPrefix ? iv.Concat(output).ToArray() : output;
        }

        private static byte[] EncryptChaCha20(byte[] plain, byte[] key32, byte[] nonce12, uint counterStart, bool noncePrefix)
        {
            var output = new byte[plain.Length];
            Span<byte> block = stackalloc byte[64];
            for (int offset = 0; offset < plain.Length; offset += 64)
            {
                uint counter = unchecked(counterStart + (uint)(offset / 64));
                CipherTransformStream.GenerateChaCha20Block(key32, nonce12, counter, block);
                int count = Math.Min(64, plain.Length - offset);
                for (int i = 0; i < count; i++)
                {
                    output[offset + i] = (byte)(plain[offset + i] ^ block[i]);
                }
            }

            return noncePrefix ? nonce12.Concat(output).ToArray() : output;
        }

        private static byte[] EncryptRijndael256Cbc(byte[] plain, byte[] key, byte[] iv32, bool ivPrefix)
        {
            int pad = 32 - plain.Length % 32;
            var padded = new byte[plain.Length + pad];
            plain.CopyTo(padded, 0);
            Array.Fill(padded, (byte)pad, plain.Length, pad);

            var cipher = new RijndaelBlockCipher(key, 256);
            var output = new byte[padded.Length];
            byte[] previous = iv32;
            var block = new byte[32];
            var encrypted = new byte[32];
            for (int offset = 0; offset < padded.Length; offset += 32)
            {
                for (int i = 0; i < 32; i++)
                {
                    block[i] = (byte)(padded[offset + i] ^ previous[i]);
                }

                cipher.EncryptBlock(block, encrypted);
                encrypted.CopyTo(output, offset);
                previous = encrypted;
            }

            return ivPrefix ? iv32.Concat(output).ToArray() : output;
        }

        private static byte[] EncryptRepeatingXor(byte[] plain, byte[] xorKey)
        {
            var output = (byte[])plain.Clone();
            UnityHeaderProbe.XorBytesRepeating(output, 0, xorKey);
            return output;
        }

        private sealed class SyncProgress<T> : IProgress<T>
        {
            private readonly Action<T> handler;

            public SyncProgress(Action<T> handler) => this.handler = handler;

            public void Report(T value) => handler(value);
        }

        private sealed class FakeDirectProbeRuntime : IGameCaptureRuntime
        {
            private readonly IReadOnlyList<CapturedProcessInfo> ownedProcesses;
            private readonly Func<int, KeyValidationContext, int, GameMemoryScanResult> scan;

            public FakeDirectProbeRuntime(
                IReadOnlyList<CapturedProcessInfo> ownedProcesses,
                Func<int, KeyValidationContext, int, GameMemoryScanResult> scan)
            {
                this.ownedProcesses = ownedProcesses;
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
                launchedId = ownedProcesses.Count > 0 ? ownedProcesses[0].Id : 50000;
                error = null;
                return true;
            }

            public IReadOnlyList<CapturedProcessInfo> RefreshOwned() => ownedProcesses;

            public bool IsProcessAlive(int processId) => true;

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
    }
}
