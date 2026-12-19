#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Fuzzing.Engine;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// Fuzzes DXIL Shader Model 6.0-6.6 container parsing, LLVM 3.7 bitcode reading, DXIL program/reflection
    /// analysis, and SPIR-V translation under both DefaultVulkan11 and full SM 6.6 bindless profiles.
    /// </summary>
    public sealed class DxilSm6Target : IFuzzTarget
    {
        private const int MaxInputSize = 256 * 1024;

        private const string Vs60SampleLevelGzipBase64 =
            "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";

        private const string Ps60AllSampleOpsDerivDiscardGzipBase64 =
            "H4sIAAAAAAAEAO1Xe1QT17qfyQwzk5CEAaJOSIBBHsbHsQOEAAVdmQTwFY6xoNUWjwkqjwoSHlLx0eZlkqP0NCouU209ybV6aE/XFVe9RzzLehJIETmoWFvFar1QKbXnelqW2hbv7X3sgYCU1bvuXfe/u5Z7sfe397e/7/d9s3fmmx95azXa9y/3Lsz4dVKcdmP6lfKMNf8MQxAknwVBOJC5oOtA7wddAjaqeBD0IByCCCEEFRUsYwjoaVtWtCTVDiQC+oS+IiThkJ5rEehTn4Yp/siEHfJUt3vaPo/zD4EXrdmgr6mvbKis2QoV56/Vrlz5Qh6kXalb+QIErQS5KEN4E7koQlI9NRdoEqvYWFe+mctHX7SG0QNHJfTL7T9BG8sH5v5+3kjQw0CnQrlObaKQnO4jnqaHQ31Cj0yz503TT9hP6LnY0w+k2li5dWoMcgoeDOUhCDolPqyBEAAmmFjz8sbWU+zJqTlFTJER0C837g6Kitni7XwIMoD5bwBe3tplOi4ol4sB6DVa/90E8LtaDfbCrfTY80SDjlsS97Pd6DKMTMs+ANuFyWGENA7dV2qm8nmaA+GaIJkmySKoFYK0UtdSt4TWFrhOQNI0zdBSsTsyMahnV1maB21f7UVTC7BV1HgusuYB7hpxNa9VZB/hpghdzTi4STzEb4WWUePnG201aGgdgXHP8FsagnYBmTbbxac37UGjE9+1g+Ge3eeWROmam8PtQR15PkCo+ZCgDBom/IbfQXO71GQe614lNNOuUvpdIZLqrrtuehL9A3ngL1GfLNe9Vnu7lXIY6db28vaf+DuJSxGWsrWERLnHSFyUAj1R6v2DUjiY1ckIUVaI5OeXTuiBF4Ud2Rqz8PWOOM3DHHtCDL82hh+JsuSeVsJJb/kdrUDUhpbYjJL/sC+yD9XLVn8QHJp19g2XkXJoquxa8kWhU0HwEmtoA2Whyl6x1RqcJo+zyYS8pMB3eZ073M46N/LCALJT4az1Ol9144sZvHG70+TFVRDy/AjCjCCL+myNS/HtHucGr3OX2VmnhlMPUs1Ijr0zt9cm69NkDyCLPrXlttjkbl58vza7GVl03pY7Yslu68yxI4vaYKrPEm+2xNMJksq35wq7LLEdxrjhgKjCJx+xxP2NjethxUstEb2W2LsJ8vuBiMfqiM8TYgeMca9Z4h7CcT1wWFB3I6tNm9XbmdsO/6oFWdynXdStze6G504GGYWjHAd6ZTqDRpsltN9NKoxM1i0OZ65q8h6gOlRAvHDq4ElXVMrvwzzlCbOvGONoTdIfjHMMs/Vq8qh4rFJFS+r8zgaDU1XhbKpAwFx0Si+u7hPvACMUsYPB67x4PY1Xu8W1E5PtkxoDzhn0Yd9MMWtU4zsMeEMfNkzijeNKgxiM45bDYMuLA5vqAQ4nhDCm0R6DnhZcRy5GTr6zwiaShibqKvVQoZ5cMENN5vGSwL1m3Y8gmAkt/O45PJ4htDAnXEVR/wS29hhOmCewHbmR5GSxETYtoCFsMtAm9WRGzNDg1ED34MlA6pnELO69ifNQ0kidu5mfsqQL1c5ebkC91F5vkuCksMenFPjUghN0z3HT8gzz3gMKm4aCFVZewgeY623YW4+Z+6TQ8nKo4h3Y24iZ75yWOyAzvj1uvB5BUBMI/BGQMYjOXcCLzntTWPPg74XCpK6wi/knsYKu5BQMzS9LmbMk5WRBQcpmLakjiXKrOldmt/TTJBrWfo7Pg6spsd1Du1npyKigNHp+4s6jNHkNtbhVRN6HCQkte2jMYUohyg1Y7oWTfR3dd79VJSGSyE4/eQUb3J9CVJox+ZGO+ylE8Ayc0LqXxsL7yZJoe8ZSJGpDUbVJRs6+TpTSZr5G1gq/ecqnan9P1S7q9m8LMkI/ZnykIqPNu6NRZRYyc0Nx5daGaNR6hCY/Q+FEG59nLCRdW2xWV4AiN/UpNxuwcv+XKxS/qtpqVRtkZJKoSy3q9lb2mC/e1Md+cfStW6ilW0UTsmZW5mavtwSwDo0tw2QTIZFYDcOSZpHfYXEj2f1kb8BhdCHPe+j2QEwV8cCc9/LaI7LDc//4XOvZc8o/n8k8y9cMFpJ7a7RqHSlgPLTE2MZStvT+NrLJi+/047uZx/Ag/rra/j6x5f43y/ZWWPWuAGYUdhk60+zWuFE43tVBC2zxzbx9vjkn57zH5/mqyS6/RLVAN/e+JX7EohDu9o8G5lZRaotEb7nU8tms1Z4766RfoD4KPPZpYGyeoVpgn3c/MG/EEi/crR5l51cRJcZOt+AUVKX4EoowwEIopqyqxthQD45s4/5h1ZLMTJZ+PgqcYb1y+JMrF/q7K3pPvLP78rVI3/zOf4taEX70Hvui48eMG9gS+z8Kv/sX3cLmZmK99O7h20dLbmPLZpZZZr4SmOl5OQspybKVUA2WW3ssszzzqqoaqxdWbtq8taHI6hVIj+1b/9adks+P3m4xV2gcX5fO6ip7MSUzWfE39+C5Xt+e/YcuZXy0/9DpQr47bdP2hXWb62u21W3cXF9kPRUlPRa+Pq5knfvobdl6aj2AuCMZFN33ijnMl26tj7olAepbLX4xh9Vy7tqlr9iPTpy7drmQb/CFS4/9tf/ld2Qg+J0W86zQb5/jaOmEWR4clJdJ4EUubZa9s1ljxpu24/WeWuEwFPF3UvzYLE4XauI6ArFXfPIyJmzMzCbrRUDNXARqc+/25gYTvpPAm5Y6TSZ8hwnh6j3tlPZGih+4xYNMxFYm4t6IeEQvTieDXE3uT+Aqdhnz25zztpw+bfYZJBcUeDuS0zsiaTTgOyvwzApnHRjNTpPbaTLgjQq8cTQMwL5qdm4gnLWUsw58czyWBd+OiL8dEH/vFz9gkNJun3zIJ+8dG+8Y5T0J8qAltseI3XCD2q7N9oyN7Z1ZLdosF5LT0vkcCPqTNedTJKetUxhMwHeZkB0KZ6PZKb2mFY8OYEO0+OsB7AdS/NAvHnRHfKePeAzOqxZ8z7OB7GoTHf4u9wKpz2fzTiDCZCPEG551tlr0ienJlXvhkbAuj1B2avo16SUXHo0is/lqpadDyc2x1G2EVhn1pfJAmK7zq5w3/5Llp1URGU8+rpbBYwZR/tzwQQCFfcpBrYAeLQg6oAMb7vwpecz+Obj3Q1L+aBTY8zIn7AOpK5cVB9Oi998DjvikI0rBNuA4o3jSMXlV5D6g4Y9rCn+d5/30sf4g0IhyOc3KDLWdywQKQEvHi/dStmipJFSS0z/J/3H05fbcxJvCf82+8eU8josJw8e5Wec0bvZY8JSb/fkZN3vGzZ5xs1/mZk/b/ytuFv3fcDN6r49Y/g+GHi/ZY5vCyOow85X/kYtt+79xMQ9N9mFGRuG/DPhORac5KYhahLm8aFQDqNB1zGJSJQU7yGAfeRUdFF4QXSJTg4wy+CFrfpeviTEHUItXRaMfk0E9LONtsbZhxjY4gXHQGM9Dn7FQVWrsjQSHEVIRt/5k8Zj3HQWsh6oizvOtkLsifEX9vbTN34d9rzpccPiHYRWraONr9lcTLr7GBxhQtVVdHI12fE572ZiqtUQqhaQpkHSq15yFZNCa1faMx4+T8pWsol3Ei/EGHJsNttQsW1qFzSdypJuQmWP/hctQJaNaIJI3B6QtrExY1vc2K6+ibgyIhsxTiQ/HIP+JVSM5gGU1MNg2PVbOeOBa7NW2BL9N1Ckfgtt8kI3ps4lbO7rKbg4fKFgzXJCZTLwPyEL/oUuXT3x0rpDvSgGko9FY1bi5roh3HDCLv8pfota9VXJdtk56u4Weq3V8PftF1Y9r5mSuUWUmD3BEo//EoS+S9xde23PtUCH//PPAH1CduiZ9DUekiniLoGdc4xnX+F9wDSN41lNcbUbZBRx/iATd/gakX8XLk1SqWazF4BeqLx3S3DpUqfZhLa+oT2OS33wzY8OTGQZIlAhtRL/THanILICsNPHaRpQmrKOZYxUuEeNDVsPAORbFqvuwmy6WZ6ap7TX0HlZ2BlaVuiGawOLkuk0jWI37DSoJIqyWWXix9HxAVhFyvcRmYCYIvz3uSr3uxbaSeLkpZAwLtoBibsD6Q9s+P9bA4OtDyA7FGTi2LyAFWBjA8to7MpopivObLbjJlBo4mx5FyccuCwycFe+aZiRiEcBwxN3xscI5mNXkxn+ffoSEjvM1zBGGOM4PMqUmzqlEYbc8wo/zYaYUgsF61byGoiHl6jCB14CxGdM8RjiPq/PtcFnhgZOHNHM/CKimWeg5jIMLWtizxps/vmed52fzdx98vJvDP0Kjx/k25ohamAg+T1YD+ZkmppmlGuRSd2D+eU1s1SYGgIXSHuDFtQSoXcekHnZBsCO2YSzBsYRnLnxgkfZ2VGig5hQiUNHBeD4LXPxAvLhs20jqH21vRs7Y1dw6sDEvLD5x3ijFBi4SgsUF+pFUq/WqK8CdjWnYIKhnxD/PqMw4chqSDG0MzI4PFz/p93df5OUtXqN8eJrev7JWVtwWCNOuaxM8PG2QDGzsTYoPj3uylukuV7IRvGjrqHAJ+qF61/jFuP8dyUbH79vsDT73oHPxeUQ5foXE8p86Fj/QZmf9bLsdSf/Zdi4Z+mr+F82J5N4cFwAA";

        private const string Cs60BuffersAtomicsGzipBase64 =
            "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";

        private const string Ps66BindlessGzipBase64 =
            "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";

        private const string Cs66BindlessGzipBase64 =
            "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";

        private static readonly Lazy<byte[][]> RealSeeds = new(() => new[]
        {
            DecodeGzipBase64(Vs60SampleLevelGzipBase64),
            DecodeGzipBase64(Ps60AllSampleOpsDerivDiscardGzipBase64),
            DecodeGzipBase64(Cs60BuffersAtomicsGzipBase64),
            DecodeGzipBase64(Ps66BindlessGzipBase64),
            DecodeGzipBase64(Cs66BindlessGzipBase64)
        });

        internal static byte[] GetCs60ComputeSeed() => RealSeeds.Value[2];

        public string Name => "dxil-sm6";
        public string Description => "DXIL SM 6.0-6.6 container parser, LLVM bitcode reader, reflection, and SPIR-V translator";

        public MutationHints Hints { get; } = new()
        {
            ProtectedPrefix = 4,
            PreferBigEndian = false,
            MaxInputBytes = MaxInputSize,
            Dictionary = Dictionaries.DxilSm6
        };

        public IEnumerable<NamedSeed> BuiltinSeeds()
        {
            byte[][] real = RealSeeds.Value;
            yield return new NamedSeed("vs_6_0_sample_level", (byte[])real[0].Clone());
            yield return new NamedSeed("ps_6_0_samples_deriv_discard", (byte[])real[1].Clone());
            yield return new NamedSeed("cs_6_0_buffers_atomics", (byte[])real[2].Clone());
            yield return new NamedSeed("ps_6_6_bindless_heap", (byte[])real[3].Clone());
            yield return new NamedSeed("cs_6_6_bindless_heap", (byte[])real[4].Clone());

            // Truncated DXBC container inside DXIL chunk header.
            byte[] truncContainer = new byte[Math.Min(real[2].Length, 96)];
            Array.Copy(real[2], truncContainer, truncContainer.Length);
            yield return new NamedSeed("dxil_truncated_container", truncContainer);

            // Truncated DXIL bitcode inside valid DXBC container wrapper.
            byte[] truncBitcode = new byte[Math.Min(real[3].Length, 384)];
            Array.Copy(real[3], truncBitcode, truncBitcode.Length);
            yield return new NamedSeed("dxil_truncated_bitcode", truncBitcode);

            // Synthetic container with malformed LLVM bitcode & invalid opcodes / heap handles.
            yield return new NamedSeed("dxil_synthetic_invalid_opcodes", BuildSyntheticContainer(
                shaderKind: 5,
                modelMajor: 6,
                modelMinor: 6,
                bitcodePayload: BuildMalformedLlvmBitcode()));

            // Synthetic container with out-of-bounds chunk table offsets.
            yield return new NamedSeed("dxil_bad_chunk_offsets", BuildBadOffsetContainer());

            // Raw LLVM bitcode wrapper without DXBC outer container.
            yield return new NamedSeed("raw_llvm_bitcode", BuildMalformedLlvmBitcode());
        }

        public byte[] Generate(FuzzRng rng)
        {
            byte[][] real = RealSeeds.Value;
            int mode = rng.Next(10);
            if (mode < 6)
            {
                // Perturb a real SM 6.0-6.6 container while keeping structural validity high.
                byte[] copy = (byte[])real[rng.Next(real.Length)].Clone();
                int mutations = rng.Next(1, 6);
                for (int i = 0; i < mutations && copy.Length > 36; i++)
                {
                    int pos = rng.Next(20, copy.Length);
                    copy[pos] ^= (byte)rng.Next(1, 256);
                }
                if (rng.Chance(15) && copy.Length > 48)
                {
                    int newLen = rng.Next(32, copy.Length);
                    Array.Resize(ref copy, newLen);
                }
                return copy;
            }

            if (mode < 9)
            {
                ushort kind = (ushort)rng.Pick(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 13, 14, 15 });
                byte major = (byte)rng.Pick(new[] { 5, 6, 6, 6, 7 });
                byte minor = (byte)rng.Pick(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 });
                byte[] bc = BuildRandomLlvmBitcode(rng);
                return BuildSyntheticContainer(kind, major, minor, bc);
            }

            return BuildRandomLlvmBitcode(rng);
        }

        public string Execute(byte[] data, FuzzContext context)
        {
            var fb = new Feedback();
            if (data.Length == 0)
            {
                return "empty";
            }

            if (data.Length > MaxInputSize)
            {
                throw new InvalidDataException($"DXIL fuzz input exceeds {MaxInputSize} bytes.");
            }

            bool hasHeader = DxilContainerParser.TryPeekProgramHeader(data, out var peekHeader);
            if (hasHeader)
            {
                fb.Add($"hdr:{peekHeader.ShaderKind}:{peekHeader.ShaderModelMajor}.{peekHeader.ShaderModelMinor}");
            }

            // 1. Metadata inspection (fast header + PSV0 + SFI0 + STAT + signature reflection).
            Fz.Controlled(() =>
            {
                var meta = DxilContainerParser.InspectMetadata(data);
                fb.Add($"meta:{meta.Header.ShaderKind}:{meta.Header.ShaderModelMajor}.{meta.Header.ShaderModelMinor}:{meta.StageDiagnostic.Code}");
            }, fb, "meta");

            // 2. Full container parse + direct LLVM bitcode decode of the embedded DXIL bitcode.
            var container = Fz.Controlled(() => DxilContainerParser.Parse(data), fb, "container");
            if (container != null)
            {
                fb.Add("in=" + Fz.Bucket(container.InputSignatures.Count));
                fb.Add("out=" + Fz.Bucket(container.OutputSignatures.Count));
                if (container.BitcodeBytes.Length > 0)
                {
                    Fz.Controlled(() =>
                    {
                        var mod = LlvmBitcodeReader.Read(container.BitcodeBytes);
                        fb.Add("bc:fn=" + Fz.Bucket(mod.Functions.Count));
                    }, fb, "bc");
                }
            }
            else if (LooksLikeLlvmBitcode(data))
            {
                Fz.Controlled(() =>
                {
                    var mod = LlvmBitcodeReader.Read(data);
                    fb.Add("rawbc:fn=" + Fz.Bucket(mod.Functions.Count));
                }, fb, "rawbc");
            }

            // 3. Program parser (any stage + strict graphics/compute stage) and preview reflection.
            var anyProgram = Fz.Controlled(() => DxilProgramParser.ParseAnyStage(data), fb, "any");
            if (anyProgram != null)
            {
                fb.Add($"prog:{anyProgram.Reflection.ShaderKind}:heap={anyProgram.Reflection.UsesDynamicDescriptorHeaps}");
                Fz.Controlled(() =>
                {
                    _ = anyProgram.Reflection.ToPreviewBuffers();
                    _ = anyProgram.Reflection.ToPreviewTextures();
                    _ = anyProgram.Reflection.ToPreviewStructuredBuffers();
                    _ = anyProgram.Reflection.ToPreviewUavs();
                    _ = anyProgram.Reflection.ToPreviewSamplers();
                    _ = anyProgram.Reflection.ToShaderPreviewStage(data);
                }, fb, "refl");
            }

            var program = Fz.Controlled(() => DxilProgramParser.Parse(data), fb, "parse");
            if (program != null)
            {
                // 4a. Translate with DefaultVulkan11 (bindless / typed-buffer / fragment-store disabled).
                byte[]? spv11 = Fz.Controlled(
                    () => DxilToSpirVTranslator.Translate(program, VulkanShaderTargetProfile.DefaultVulkan11),
                    fb,
                    "spv11");
                if (spv11 != null)
                {
                    if (!DxilToSpirVTranslator.TryValidateSpirVWords(spv11, out string? spvErr, out var sum))
                    {
                        throw new InvalidOperationException($"DxilToSpirVTranslator (DefaultVulkan11) produced invalid SPIR-V: {spvErr}");
                    }
                    fb.Add("spv11ops=" + Fz.Bucket(sum.InstructionCount));
                }

                // 4b. Translate with Full SM 6.6 profile (descriptor indexing, typed buffers, atomics).
                byte[]? spv66 = Fz.Controlled(
                    () => DxilToSpirVTranslator.Translate(program, VulkanShaderTargetProfile.FullSm66),
                    fb,
                    "spv66");
                if (spv66 != null)
                {
                    if (!DxilToSpirVTranslator.TryValidateSpirVWords(spv66, out string? spvErr, out var sum))
                    {
                        throw new InvalidOperationException($"DxilToSpirVTranslator (FullSm66) produced invalid SPIR-V: {spvErr}");
                    }
                    fb.Add("spv66ops=" + Fz.Bucket(sum.InstructionCount));
                }
            }

            return fb.ToString();
        }

        private static bool LooksLikeLlvmBitcode(ReadOnlySpan<byte> data)
        {
            if (data.Length < 4)
            {
                return false;
            }
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data);
            return magic == 0xDEC04342u || magic == 0x0B17C0DEu;
        }

        private static byte[] DecodeGzipBase64(string gzBase64)
        {
            byte[] compressed = Convert.FromBase64String(gzBase64);
            using var input = new MemoryStream(compressed);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            return output.ToArray();
        }

        internal static byte[] BuildSyntheticContainer(
            ushort shaderKind,
            byte modelMajor,
            byte modelMinor,
            byte[] bitcodePayload)
        {
            // Build DXIL chunk: 24-byte DXIL program header + LLVM bitcode bytes.
            int dxilChunkLen = 24 + bitcodePayload.Length;
            byte[] dxilChunk = new byte[dxilChunkLen];
            uint versionWord = ((uint)shaderKind << 16) | ((uint)(modelMajor & 0xF) << 4) | (uint)(modelMinor & 0xF);
            BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(0, 4), versionWord);
            BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(4, 4), (uint)(dxilChunkLen / 4));
            dxilChunk[8] = (byte)'D';
            dxilChunk[9] = (byte)'X';
            dxilChunk[10] = (byte)'I';
            dxilChunk[11] = (byte)'L';
            BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(12, 4), 0x00000100u); // DxilVersion 1.0
            BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(16, 4), 16u);         // BitcodeOffset relative to magic
            BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(20, 4), (uint)bitcodePayload.Length);
            Buffer.BlockCopy(bitcodePayload, 0, dxilChunk, 24, bitcodePayload.Length);

            // Minimal SFI0 chunk (8-byte feature flags).
            byte[] sfi0 = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(sfi0, 0x0000000000040000UL);

            var chunks = new (string FourCc, byte[] Data)[]
            {
                ("SFI0", sfi0),
                ("DXIL", dxilChunk)
            };

            int headerSize = 32 + chunks.Length * 4;
            int totalSize = headerSize;
            for (int i = 0; i < chunks.Length; i++)
            {
                totalSize += 8 + chunks[i].Data.Length;
            }

            byte[] result = new byte[totalSize];
            result[0] = (byte)'D';
            result[1] = (byte)'X';
            result[2] = (byte)'B';
            result[3] = (byte)'C';
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20, 4), 1u); // major=1, minor=0
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24, 4), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28, 4), (uint)chunks.Length);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4, 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4, 4), (uint)chunks[i].Data.Length);
                Buffer.BlockCopy(chunks[i].Data, 0, result, cursor + 8, chunks[i].Data.Length);
                cursor += 8 + chunks[i].Data.Length;
            }

            return result;
        }

        private static byte[] BuildBadOffsetContainer()
        {
            byte[] buf = new byte[64];
            buf[0] = (byte)'D'; buf[1] = (byte)'X'; buf[2] = (byte)'B'; buf[3] = (byte)'C';
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), 64u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 3u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), 44u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), 0xFFFFFFF0u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), 12u);
            Encoding.ASCII.GetBytes("DXIL", buf.AsSpan(44, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 0x7FFFFFFFu);
            return buf;
        }

        private static byte[] BuildMalformedLlvmBitcode()
        {
            // Standard LLVM bitcode magic "BC\xC0\xDE" followed by ENTER_SUBBLOCK(MODULE_BLOCK=8) and bogus records.
            return new byte[]
            {
                0x42, 0x43, 0xC0, 0xDE,
                0x21, 0x0C, 0x00, 0x00,
                0x04, 0x00, 0x00, 0x00,
                0x0B, 0x02, 0x21, 0x00,
                0xFF, 0xFF, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00
            };
        }

        private static byte[] BuildRandomLlvmBitcode(FuzzRng rng)
        {
            int len = rng.Next(8, 256) & ~3;
            if (len < 8) len = 8;
            byte[] buf = new byte[len];
            rng.NextBytes(buf);
            buf[0] = 0x42; buf[1] = 0x43; buf[2] = 0xC0; buf[3] = 0xDE;
            return buf;
        }
    }
}
