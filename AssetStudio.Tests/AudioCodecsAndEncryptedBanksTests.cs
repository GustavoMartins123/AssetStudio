#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.SpecializedExport;
using AssetStudio.UseCases;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests
{
    public sealed class AudioCodecsAndEncryptedBanksTests
    {
        // Real RFC 6716 Opus packets of a synthetic 440 Hz sine wave at 48 kHz (mono, 16x20ms packets, preSkip=312).
        private const string SyntheticOpus440HzMonoBase64 =
            "OAEQADMB+Hy/LUqAkmJ7/hKyUEXQpihfRQrNh4aNCrTZ1lV7qn9BE9tMXK5zM8429OVhE853vpl6zagRzK3sWDn/l7YPPpbP/qCTGr8hDqXq0mbSTd6Ku7Ob6/gOAfC/Y4qUejDveqbdz7ziVIOqwzzdZsa8waWF1lQYbWtaR257Uq0aivOKK/lVO/XFdIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAJW/6mfCENJ4MV1Dli6hyxtatggzM7UQ59CIc+it2JbdU+XeqRKr4r/MjqVF93QE3j+HIdKgY0zwb0/IM5xOV9v6fIVWK0gLdhIuuDzGWNLCpaN1u64it+1iWYnCvstFkXIu+t59BDOIQ0zM5pPkdIyFtPsrTrOcGBr8I5+TxvwGLwA+Kynni/FHrxDfsxudR6EfmBXC2RklNgKx81+U+BwskV1aVUZ/IqA9OjfvSrNAYYy3eR3C2DwqF7IXiiMtR2KwFPDzT1NBWOArLvjni82/0PsSHXgkYmbGQC5vg1ledMfiWq4sQsgHeEnN6Z4vlmJpN87s7OpKNuxh+2SeuZbwfWwcvJdyFHQ+wMMo3QVgIzOQOEMLVgdgMz1GaW9Dm7bjS6vmyF83MtMwvDrTA28gvAutMoAgwZOkibwRe7CAPitgHjmdEfVEO/tmLugPYM7DvrcQuRSUAXG9xz5mqr99IxtmQQkkeZ1+GFvJuR2lgCZQLykpcgPUyto6a0zqkWVfgJZK3/AI5XdyjsOEc/muI0JNdn7p1ln27il/kANP2gyU3FnGEjdNrZndS/kuxbgaDVgh57TRhbtvtCtPlt2dj994pis/MiRU9vGxXfVP9V68Mqf6poLeoOG29FDeuFHCnCiA/3HfvZmVo0p35/up0CZuSo0UP9Ry+V9cZgEkg3uwgD4q7nM9hXRvNcn8RLJ5OuTElBcYqr1zTOIY/mh0AhHqiLVQcIO/Z3o6/K8qPQmfO1qOPZ8lhKuS2uOvawvPdyOvS/ZdIsg40t6u34jQDKEfSqpHrKON84wsjpINt1M8u+GQyl7sTbcLGcc0J64Ts2z/7oNfngQJZ4Ei7SImWdHS9g8DPnk3CQzo/6SD1iKWIJxZX2z+viyvq2Onghm48FisXK+E/NXypxl/TGxhAC0j/TLJPFGfxRxn9+q4eNPKhRP7sAA+K2AdEuerifHYZfsaOFcTW4lDQwYg+MuwAfQveDS1nlggTpT8wuKdqYvQqM3gmeieoam5f7RouYqTszdCn99Z2jOAlV/CVnPYmZyiiqw7Jw8APWYblMo0/6e7ogEIVI0UOCMwD/JLQ1F4fEcODE0zeORkV/mBajDTReK8qHAajC2vUoaFfrpGcLFwTk/w3XQZiB3mugzOY84ZzTbobSWRvXHbk/6c54brg6FTvQ/UAfRmEhOLrovsFu0dUDig6PuxgD4rbIwJnaVbgboxDU3OoZ9dSEtumTaBd81Oj6hFYlkflDmTzqBB1MuT45QieH0DLQ8kwyVBxtHM7flssxvt/H8O4P+fvYsNJjjvVgYLxpjs+i7H63QCgfoRp6ZwVRlyQ7T1dRK0oSFF4CZ7WHMD8LEG4UQbmDwN0zBxk8dSR7vaLvmOYqqWVN8i/s0VbJRHUW4nUDkrXDfCqV8bq9bHrJnPHOqx1ZDm3c/GL1JNNi2r5B9oijvIdDkdBcNkZ1ONTvQCuVF/e7EAPirJ992yO0feCMne1KYfL3a2UUwUpSFBMCN5hfBQGX+UN+Wu6IigucIYYwl23LzLcEgPG9ArWUvLIn01jCi739SAFIpCTaWbSYmIZz6ZM/2ClQeU6ir5ckLnIHhytd6rJEWboiKnbRZ1OO4N1qY7fQBaIScKW7wNU9CBmCh/JwN++bolA6A1On7PwamGdVkV0x+60+hw9Xbu+9CcyXS7fGPmdj3WXTOZ1Bc8cGKnU0PZ2eBseZuEX+v2sHor15tKKOmF+7BAPittApNTShRlHX6ckBP4vH7+zXfT0pW7KQZOYPm4VV21Fd5wjfN75r5jSDvU+rlckyOXH60Yoa9G5L2GPhQevvgZLAXm+SlfkUvXHogtVHhfdTGPOs5HSCBba8ahApd6nWKlk/QRkyofIOS9Ugr+3A0HY+m1GF7S4r/aFZbT7s7H77xTFZ+hC2p7eNiu+qf6r1/Cp/qmgt6g4bZoLeq4PB04UQH+47MyaNWjSnfn+6nQJm5iqRY/1H5pc4cmikVh+7CAPirucz2FdG81yfxEsnk65MSW5Pvpb4gtSQd3Y3XWk86PBhTbC1Gv/yuUYbevqkZtCLMAozCZipEf4ITZke4sE8wqZVPUHr8M4VeF0Ikpuj7DBt2DKKl3B+AyFjfkdqaFqN5OXrBK/knc97C2PZsvp4jq/PA+vzwdL88a8urYuuweHTQZ9hIZ0f9JBpMswfhTuLK+2f18WV9dl5HBDNx8dOxcr4T81fKnGX9MbGEALSP9Msk8UZ/pHGf36rh408qFFHuwgD4rYB0S56uJ8dhl+xo4VxNbiX6B+I9UF1ekbPB/K2rHQM8lpIDrF4AtG8baCGD5nOtoLhOmKpXzoZER4Y3ZO6uR2MJmR05i7ZgnAyPLa6wy2Hu9RGBt5jPX+Mrue09A4KSWR8D1VDb0PMySZ4V2mapzZT/Ut/yK0YXtO9OgPF8yMbC2XG0NCv10jOFjL5yfp/roMxA7zXQZnOOYs5pqSW0lkb1w/6duXOeG64PRa70P1AH0YWDzi66L7BbtG1A4oOl7sYA+K2yMCZ2lW4G6MQ1NzqGfXUQVrxaSIWo1Fj5ekOhydq86A9uoXkyBIPHMBTbKMVKPVJVNQe+x7LGPM98mXc1R06HcL3tg/YshTEPAUUu6RCtqH8G2mD6wOyIpnbTomIS1QhkQT/s2t7OBvqz2tPRZJa9wYxAm/CMwnt/uaxfTAYH5jmWViqt8we2aKtkojqLcToqlfFwIAVSvjdXrY4mRzxzqsdWQ5t3Pxi9STTYtq+QfaIo7yHQ5E+XDZGdTjU70ArlRf/uxQD4qyffdsjtH3gjJ3tSmHy92tlFMFKUhMKnVeYXwUBl/lDwljkfdPx5GPTGrOO4T95G+aYevz7m7fP+hiMjGEEoUJ6Jv5B3Scn4PiBGJJk5Aylxp2xpp6oqgzmzE5EQcIn/tdp1wg0jzGtXVV+ley7zB5gE7P2u0OIEysHswVozzs+LoubsbQGp0/Z+DUwzJHHbpj91p9Dh6u3d96E5kul248fM7HusumczqC544MVNS4ezs8DYFDcIv9/aweivXm0oo6YX7sMA+K20Ck1NKFGUdfpyQE/i8fySPxrLoZNbjuaE6sc2M2oQHJ0FbQO836ht+lc0LieXPJ4tiTfbddr5Du6ihA5pYjeHiuHabEhk7YHLG7XoG/cYfkRh5kxSNArXKklPfu0UO+p/o0jTNJptpJlR5MkQV/bgySz/Viiy9p9hWUBGy2nz1Y/feKYrP0IWwHi/0GJU/1Xrwyp/qmgt6g4bb0UN64UcKcKID/cdmZNGrRnGf5/up0CZuAsM2P9R+aXOHJopFYXuxAD4q7nM9hXRvNcn8RLJ5OuTEluT76W+OZsQHd2N11pPOjwYU2wtRr/8rlCdzyqoKz/Z+9ymdaKQsbRlTBAdjrZuLEA0jEiot6x9PLXe4DTXPd9PXE35Ar6BHqQZyUj0znOydswCOSRSwzWrOwxkCc1IJ7W7zr88CB3PBnj6XpZtN0QuwePJoZ9nEmkg7uIaxFLEE4sr7Z/XhRs40gweCGbj46di5Xw4c1fKnGX9MbRAALSP9Msk8UZ/nHGf36rh408qFE/uwgD4rYB0S56uJ8dhl+xo4VxNbiX6B+JAQ2yryHxlsj4DhbAQaind7H8s+H+CsSEMEZPAjJ4+ENUBRjEghHSYKWvh8Ke0iUq3HSMpqKNGeCrxsethpeedIGpYV9EsT76g7XEu5X+P8XbM+e30OSDm9UjmUzVMVAH1BlGHAs3beK8syMbC2XG0NCv10jOFjL5yfp/roMzeIHXQZnOOYs5pu1m0lkb1w/6duXOeG64PRa70P1AH0YWDzja6L7BbtHVA4oOl7j4B+LVGJOMx75n+HCkhS+1CoQ30d0H31NdBUFctkhE1/zaMp8QF8oFwO5XU5vkIp2Vf2F9yTg7vVzc5qwJyKa05OKT7Dg+ssEj4y06BpOU5SxlqnuM37Q0YqZrGAqUupwwe1ZQNQCOVWitqE5Duj039c1OKzqksa6IZrCHItaRE5BSUXz1+vvEawGNsgwkH/4xUqJMD725iX7k0xYAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABacNsTFdBpPBlplXBbzBAMtMDN5ggCowYoH7Lc4tShsZZ+egqrWMs/M+TSxI3vL28HKtdAosPNDrTVVODsksSsbnvKW/3lWtgzOA9vBL+c0h7EgyLjNZFwwS8+kqqPwmksTh+hm0aCi3udoaE8iFPKC73aJBJLJWGYdS+dgKN4Q42ZWAGas";

        // Real RFC 6716 Opus packets of a synthetic 440 Hz sine wave at 48 kHz (stereo, 16x20ms packets, preSkip=312).
        private const string SyntheticOpus440HzStereoBase64 =
            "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";

        private readonly ITestOutputHelper _output;

        public AudioCodecsAndEncryptedBanksTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void WwiseOpus_AllThreeFormatTags_DirectPcmPreviewDecoding_ProducesReal440HzWaveformAndFailsClosed()
        {
            Assert.True(WwiseOpusPcmDecoder.IsDecoderAvailable, "FFmpeg AV_CODEC_ID_OPUS decoder should be available.");

            var (monoPreSkip, monoPackets) = UnpackOpusFixture(SyntheticOpus440HzMonoBase64);
            var (stereoPreSkip, stereoPackets) = UnpackOpusFixture(SyntheticOpus440HzStereoBase64);

            string tempDir = CreateTempDir("wwise_opus_pcm");
            try
            {
                var cases = new[]
                {
                    ("tone_3039_stereo.wem", WwiseOpusExtractor.FormatTagOpusWem, 2, stereoPreSkip, stereoPackets, WwiseOpusPacketFraming.SeekTableUInt16LE, true),
                    ("tone_3040_mono.wem", WwiseOpusExtractor.FormatTagOpusNx, 1, monoPreSkip, monoPackets, WwiseOpusPacketFraming.SwitchOpusNxUInt32BE, false),
                    ("tone_3041_stereo.wem", WwiseOpusExtractor.FormatTagOpus, 2, stereoPreSkip, stereoPackets, WwiseOpusPacketFraming.LengthPrefixedUInt16BE, false)
                };

                var wwiseModule = new WwiseAudioModule();
                var useCases = new ExternalMiddlewareUseCases();

                foreach (var (fileName, tag, channels, preSkip, packets, expectedFraming, withLoop) in cases)
                {
                    byte[] wem = BuildWwiseOpusWem(tag, channels, 48000, preSkip, packets, withLoop ? 1000u : null, withLoop ? 8000u : null);
                    string wemPath = Path.Combine(tempDir, fileName);
                    File.WriteAllBytes(wemPath, wem);

                    // 1) Direct streaming PCM WAV decode via WwiseOpusPcmDecoder
                    using (var srcMs = new MemoryStream(wem, writable: false))
                    using (var dstMs = new MemoryStream())
                    {
                        var dec = WwiseOpusPcmDecoder.DecodeToWavStream(srcMs, dstMs, embedSmplLoopChunk: true);
                        Assert.True(dec.Success, $"{fileName}: {dec.Diagnostic}");
                        Assert.Equal(48000, dec.SampleRate);
                        Assert.Equal(channels, dec.Channels);
                        Assert.Equal(16, dec.BitsPerSample);
                        Assert.Equal(packets.Count, dec.PacketsDecoded);
                        Assert.Equal(expectedFraming, dec.Header!.Framing);
                        Assert.True(dec.DecodedSamplesPerChannel >= 14000, $"Expected >=14000 audible samples, got {dec.DecodedSamplesPerChannel}");
                        Assert.Equal(withLoop, dec.SmplChunkWritten);

                        byte[] wav = dstMs.ToArray();
                        Assert.True(AudioMetadataExporter.TryInspectWav(wav, out var wavInfo));
                        Assert.Equal(48000, wavInfo.SampleRate);
                        Assert.Equal(channels, wavInfo.Channels);
                        Assert.Equal(16, wavInfo.BitsPerSample);
                        Assert.Equal(withLoop, wavInfo.HasSmplChunk);

                        var stats = AnalyzePcm16Wav(wav, channels, 48000);
                        Assert.True(stats.Rms > 0.30, $"{fileName} RMS too low: {stats.Rms:F4}");
                        Assert.True(stats.Peak > 0.50, $"{fileName} peak too low: {stats.Peak:F4}");
                        Assert.InRange(stats.EstimatedFrequencyHz, 390.0, 490.0);
                    }

                    // 2) Preview via WwiseAudioModule + ExternalMiddlewareUseCases produces real PCM WAV
                    var input = ExternalDiscoveryInput.FromFile(wemPath, tempDir);
                    var readRes = wwiseModule.ReadContainer(input, ExternalResourceLimits.Default);
                    Assert.True(readRes.Success, readRes.ErrorMessage);
                    var streamDesc = Assert.Single(readRes.Resource!.Streams);
                    Assert.True(streamDesc.IsDecodable);

                    var previewRes = useCases.CreateAudioPreview(readRes.Resource!, streamDesc, new ExternalPreviewOptions { MaxDurationSeconds = 0.15 });
                    Assert.True(previewRes.Success, previewRes.ErrorMessage);
                    Assert.NotNull(previewRes.WavBytes);
                    Assert.True(AudioMetadataExporter.TryInspectWav(previewRes.WavBytes!, out var previewWavInfo));
                    Assert.Equal(48000, previewWavInfo.SampleRate);
                    Assert.Equal(channels, previewWavInfo.Channels);
                    Assert.True(previewRes.IsTruncated);
                    Assert.InRange(previewWavInfo.DurationSeconds, 0.10, 0.16);
                    Assert.True(AnalyzePcm16Wav(previewRes.WavBytes!, channels, 48000).Rms > 0.25);
                }

                // 3) Fail-closed checks: truncated WEM, invalid RFC 6716 TOC code-3 padding, and corrupt random Opus payload
                byte[] validWem = BuildWwiseOpusWem(WwiseOpusExtractor.FormatTagOpusWem, 1, 48000, monoPreSkip, monoPackets, null, null);
                var truncRes = WwiseOpusPcmDecoder.DecodeToWav(validWem.AsSpan(0, validWem.Length / 2), out byte[] truncWav);
                Assert.False(truncRes.Success);
                Assert.Empty(truncWav);

                Assert.False(WwiseOpusPcmDecoder.ValidateOpusPacketFraming(Array.Empty<byte>(), out _, out _, out _));
                Assert.False(WwiseOpusPcmDecoder.ValidateOpusPacketFraming(new byte[] { 0xFF, 0x00 }, out _, out _, out _)); // code 3, M=0 invalid
                Assert.False(WwiseOpusPcmDecoder.ValidateOpusPacketFraming(new byte[] { 0xFD, 0x01, 0x02, 0x03 }, out _, out _, out _)); // code 1 odd payload (3 bytes) invalid

                // Corrupt payload with impossible code-2 frame length inside valid WEM framing -> fails closed
                byte[] badPkt = { 0xFE, 0xFF, 0xFF, 0x01 }; // code 2 declaring length > packet size
                byte[] badWem = BuildWwiseOpusWem(WwiseOpusExtractor.FormatTagOpusWem, 1, 48000, 312, new List<byte[]> { badPkt }, null, null);
                var badRes = WwiseOpusPcmDecoder.DecodeToWav(badWem, out byte[] badWav);
                Assert.False(badRes.Success);
                Assert.Empty(badWav);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void WwiseXma2_Format0x0166And0x0165_DirectPcmDecoding_ProducesRealWaveformAndFailsClosed()
        {
            Assert.True(WwiseXma2PcmDecoder.IsDecoderAvailable, "FFmpeg AV_CODEC_ID_XMA2 decoder should be available.");

            byte[] validPacket = BuildValidNonSilentXma2Packet(frameCount: 4);
            byte[][] packets = { validPacket, validPacket, validPacket, validPacket };

            byte[] wem0166Le = BuildXma2Wem0166(channels: 1, sampleRate: 48000, packets: packets, loopBegin: 512, loopLength: 4096);
            byte[] wem0165Be = BuildXma1WithXma2ChunkRifx(channels: 1, sampleRate: 48000, packets: packets);

            string tempDir = CreateTempDir("wwise_xma2_pcm");
            try
            {
                var wwiseModule = new WwiseAudioModule();
                var useCases = new ExternalMiddlewareUseCases();

                foreach (var (fileName, wemBytes, expectLoop) in new[]
                {
                    ("sfx_xma2_0166.wem", wem0166Le, true),
                    ("sfx_xma1_0165_be.wem", wem0165Be, false)
                })
                {
                    string path = Path.Combine(tempDir, fileName);
                    File.WriteAllBytes(path, wemBytes);

                    // 1) Direct streaming decode via WwiseXma2PcmDecoder
                    using (var srcMs = new MemoryStream(wemBytes, writable: false))
                    using (var dstMs = new MemoryStream())
                    {
                        var dec = WwiseXma2PcmDecoder.DecodeToWavStream(srcMs, dstMs, embedSmplLoopChunk: true);
                        Assert.True(dec.Success, $"{fileName}: {dec.Diagnostic}");
                        Assert.Equal(48000, dec.SampleRate);
                        Assert.Equal(1, dec.Channels);
                        Assert.Equal(16, dec.BitsPerSample);
                        Assert.Equal(packets.Length, dec.PacketsDecoded);
                        Assert.True(dec.DecodedSamplesPerChannel >= 4096, $"Expected >=4096 samples, got {dec.DecodedSamplesPerChannel}");
                        Assert.Equal(expectLoop, dec.SmplChunkWritten);

                        byte[] wav = dstMs.ToArray();
                        Assert.True(AudioMetadataExporter.TryInspectWav(wav, out var wavInfo));
                        Assert.Equal(48000, wavInfo.SampleRate);
                        Assert.Equal(1, wavInfo.Channels);
                        Assert.Equal(16, wavInfo.BitsPerSample);
                        Assert.Equal(expectLoop, wavInfo.HasSmplChunk);

                        var stats = AnalyzePcm16Wav(wav, 1, 48000);
                        Assert.True(stats.Rms > 0.0005, $"{fileName} decoded waveform must be non-silent (RMS={stats.Rms:F6})");
                        Assert.True(stats.Peak > 0.001, $"{fileName} decoded waveform peak must be non-zero (Peak={stats.Peak:F6})");
                        Assert.True(stats.ZeroCrossings > 20, $"{fileName} decoded waveform should contain real oscillating IMDCT signal");
                    }

                    // 2) Full WwiseAudioModule + ExternalMiddlewareUseCases preview & WAV export
                    var input = ExternalDiscoveryInput.FromFile(path, tempDir);
                    var readRes = wwiseModule.ReadContainer(input, ExternalResourceLimits.Default);
                    Assert.True(readRes.Success, readRes.ErrorMessage);
                    var streamDesc = Assert.Single(readRes.Resource!.Streams);
                    Assert.True(streamDesc.IsDecodable, streamDesc.UnsupportedReason);

                    var preview = useCases.CreateAudioPreview(readRes.Resource!, streamDesc, new ExternalPreviewOptions { MaxDurationSeconds = 0.08 });
                    Assert.True(preview.Success, preview.ErrorMessage);
                    Assert.NotNull(preview.WavBytes);
                    Assert.True(AudioMetadataExporter.TryInspectWav(preview.WavBytes!, out var prevWav));
                    Assert.Equal(48000, prevWav.SampleRate);
                    Assert.True(preview.IsTruncated);
                    Assert.True(AnalyzePcm16Wav(preview.WavBytes!, 1, 48000).Peak > 0.001);

                    string expDir = Path.Combine(tempDir, Path.GetFileNameWithoutExtension(fileName) + "_out");
                    var expRes = wwiseModule.Exporter!.Export(input, readRes.Resource!, expDir);
                    Assert.True(expRes.Success, expRes.ErrorMessage);
                    var expEntry = Assert.Single(expRes.Streams);
                    Assert.True(expEntry.Exported);
                    Assert.EndsWith(".wav", expEntry.OutputPath!, StringComparison.OrdinalIgnoreCase);
                    Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(expEntry.OutputPath!), out _));
                }

                // 3) Fail-closed on zero-filled placeholder packets, truncated packets, and corrupt bitstream
                byte[] zeroPayloadPacket = new byte[WwiseXma2Extractor.PacketSizeBytes];
                BinaryPrimitives.WriteUInt32BigEndian(zeroPayloadPacket.AsSpan(0, 4), (4u << 26) | (0u << 11) | (1u << 8));
                byte[] zeroWem = BuildXma2Wem0166(1, 48000, new[] { zeroPayloadPacket });
                var zeroRes = WwiseXma2PcmDecoder.DecodeToWav(zeroWem, out byte[] zeroWav);
                Assert.False(zeroRes.Success);
                Assert.Empty(zeroWav);

                byte[] corruptPacket = (byte[])validPacket.Clone();
                corruptPacket[10] ^= 0xFF;
                corruptPacket[11] ^= 0xAA;
                byte[] corruptWem = BuildXma2Wem0166(1, 48000, new[] { corruptPacket });
                var corruptRes = WwiseXma2PcmDecoder.DecodeToWav(corruptWem, out byte[] corruptWav);
                Assert.False(corruptRes.Success);
                Assert.Empty(corruptWav);

                var truncRes = WwiseXma2PcmDecoder.DecodeToWav(wem0166Le.AsSpan(0, wem0166Le.Length - 512), out byte[] truncWav);
                Assert.False(truncRes.Success);
                Assert.Empty(truncWav);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void CriHca_Type1AndType56WithSubkey_RoundtripDecryption_BitExactAndFailClosedOnWrongKey()
        {
            // Verify exact subkey multiplier formula: keyCode * ((subKey << 16) | ((~subKey + 2) & 0xFFFF))
            const ulong syntheticKey = 0x1122334455667788UL;
            const ushort syntheticSubkey = 0x2B4D;
            ulong expectedEffective = unchecked(syntheticKey * (((ulong)syntheticSubkey << 16) | ((uint)(~syntheticSubkey + 2) & 0xFFFFu)));
            Assert.Equal(expectedEffective, CriHcaCipher.ComputeEffectiveKey(syntheticKey, syntheticSubkey));

            byte[] plainHca = BuildValidSyntheticHca(channels: 2, sampleRate: 48000, frameCount: 6, cipherType: 0);
            var refDecode = CriHcaDecoder.DecodeToWav(plainHca);
            Assert.True(refDecode.Success, refDecode.Diagnostic);
            Assert.NotEmpty(refDecode.WavBytes);

            // 1) Type 1 (fixed default table)
            byte[] encType1 = EncryptHca(plainHca, CriHcaCipher.CipherTypeDefault, keyCode: 0UL, subKey: 0);
            var refuseType1 = CriHcaDecoder.DecodeToWav(encType1);
            Assert.False(refuseType1.Success);
            Assert.True(refuseType1.IsProtectedOrEncrypted);
            Assert.Contains("64-bit key profile", refuseType1.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var decType1 = CriHcaDecoder.DecodeToWav(encType1, awbSubkey: 0, decryptionKey: 0UL);
            Assert.True(decType1.Success, decType1.Diagnostic);
            Assert.Equal(refDecode.WavBytes, decType1.WavBytes);

            // 2) Type 56 with 64-bit keyCode only (subKey = 0)
            byte[] encType56NoSub = EncryptHca(plainHca, CriHcaCipher.CipherTypeKeyed, syntheticKey, subKey: 0);
            var decType56NoSub = CriHcaDecoder.DecodeToWav(encType56NoSub, awbSubkey: 0, decryptionKey: syntheticKey);
            Assert.True(decType56NoSub.Success, decType56NoSub.Diagnostic);
            Assert.Equal(refDecode.WavBytes, decType56NoSub.WavBytes);

            // 3) Type 56 with 64-bit keyCode + 16-bit subKey
            byte[] encType56WithSub = EncryptHca(plainHca, CriHcaCipher.CipherTypeKeyed, syntheticKey, syntheticSubkey);
            var decType56WithSub = CriHcaDecoder.DecodeToWav(encType56WithSub, awbSubkey: syntheticSubkey, decryptionKey: syntheticKey);
            Assert.True(decType56WithSub.Success, decType56WithSub.Diagnostic);
            Assert.Equal(refDecode.WavBytes, decType56WithSub.WavBytes);

            // Streaming stream-to-stream HCA container decryption produces valid unencrypted HCA bit-exact to original PCM!
            using (var encMs = new MemoryStream(encType56WithSub, writable: false))
            using (var plainOutMs = new MemoryStream())
            {
                bool ok = CriHcaCipher.TryDecryptHcaToStream(encMs, plainOutMs, syntheticKey, syntheticSubkey, out string? diag);
                Assert.True(ok, diag);
                var plainAgain = CriHcaDecoder.DecodeToWav(plainOutMs.ToArray());
                Assert.True(plainAgain.Success, plainAgain.Diagnostic);
                Assert.Equal(refDecode.WavBytes, plainAgain.WavBytes);
            }

            // 4) Strict fail-closed rejection on wrong 64-bit keyCode, wrong subKey, and corrupt CRC16!
            var wrongKeyRes = CriHcaDecoder.DecodeToWav(encType56WithSub, awbSubkey: syntheticSubkey, decryptionKey: 0x9988776655443322UL);
            Assert.False(wrongKeyRes.Success);
            Assert.True(wrongKeyRes.IsProtectedOrEncrypted);
            Assert.Empty(wrongKeyRes.WavBytes);
            Assert.Contains("64-bit key profile", wrongKeyRes.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var wrongSubkeyRes = CriHcaDecoder.DecodeToWav(encType56WithSub, awbSubkey: 0x1234, decryptionKey: syntheticKey);
            Assert.False(wrongSubkeyRes.Success);
            Assert.Empty(wrongSubkeyRes.WavBytes);

            byte[] corruptCrc = (byte[])encType56WithSub.Clone();
            corruptCrc[^1] ^= 0xFF;
            var corruptCrcRes = CriHcaDecoder.DecodeToWav(corruptCrc, awbSubkey: syntheticSubkey, decryptionKey: syntheticKey);
            Assert.False(corruptCrcRes.Success);
            Assert.Empty(corruptCrcRes.WavBytes);

            // 5) Full module + KeyProfiles integration on standalone .hca and AFS2 .awb
            string tempDir = CreateTempDir("cri_hca_crypto");
            try
            {
                string hcaPath = Path.Combine(tempDir, "bgm_encrypted.hca");
                File.WriteAllBytes(hcaPath, encType56WithSub);
                string awbPath = Path.Combine(tempDir, "voices_subkey.awb");
                File.WriteAllBytes(awbPath, BuildAfs2Archive(syntheticSubkey, new[] { (0u, encType56WithSub) }));

                var profiles = ExternalMiddlewareKeyProfileSet.Empty.WithCriwareHcaKey(new CriwareHcaKeyProfile
                {
                    Name = "synthetic_cri_profile",
                    Pattern = "*.hca",
                    KeyCode = syntheticKey,
                    SubKey = syntheticSubkey
                }).WithCriwareHcaKey(new CriwareHcaKeyProfile
                {
                    Name = "synthetic_awb_profile",
                    Pattern = "*.awb",
                    KeyCode = syntheticKey
                });

                var useCases = new ExternalMiddlewareUseCases(keyProfiles: profiles);
                var hcaRead = useCases.InspectFile(hcaPath, tempDir);
                Assert.True(hcaRead.Success, hcaRead.ErrorMessage);
                Assert.False(hcaRead.Resource!.IsEncrypted);
                Assert.True(hcaRead.Resource.Streams[0].IsDecodable);

                var hcaPrev = useCases.CreateAudioPreview(hcaRead.Resource, hcaRead.Resource.Streams[0]);
                Assert.True(hcaPrev.Success, hcaPrev.ErrorMessage);
                Assert.Equal(refDecode.WavBytes, hcaPrev.WavBytes);

                var awbRead = useCases.InspectFile(awbPath, tempDir);
                Assert.True(awbRead.Success, awbRead.ErrorMessage);
                Assert.False(awbRead.Resource!.IsEncrypted);
                Assert.True(awbRead.Resource.Streams[0].IsDecodable);

                string outDir = Path.Combine(tempDir, "out_awb");
                var awbExp = useCases.ExportResource(awbRead.Resource, outDir);
                Assert.True(awbExp.Success, awbExp.ErrorMessage);
                Assert.Single(awbExp.Streams, s => s.Exported);
                Assert.Equal(refDecode.WavBytes, File.ReadAllBytes(awbExp.Streams[0].OutputPath!));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void FmodEncryptedBankAndFsb5_BitReversedAndPlainXor_RoundtripDecryptionAndFailClosed()
        {
            // Verify BitReverse8 properties
            Assert.Equal((byte)0x80, FmodFsb5Cipher.BitReverse8(0x01));
            Assert.Equal((byte)0x01, FmodFsb5Cipher.BitReverse8(0x80));
            Assert.Equal((byte)0x62, FmodFsb5Cipher.BitReverse8((byte)'F'));

            const string syntheticUtf8Key = "TestSyntheticFmodKey_2026!";
            byte[] utf8KeyBytes = Encoding.UTF8.GetBytes(syntheticUtf8Key);
            byte[] hexKeyBytes = { 0x3A, 0x91, 0xC4, 0x07, 0x5E, 0xB2, 0x19, 0x8F };

            // Build reference plaintext FSB5 containing 2 subsounds (PCM16 + IMA-ADPCM)
            byte[] plainFsb5 = BuildMultiSubsoundPlainFsb5();
            var refParsed = FmodBankParser.Parse(plainFsb5);
            Assert.True(refParsed.IsValid);
            Assert.Equal(2, refParsed.Subsounds.Count);
            byte[] refWav0;
            byte[] refWav1;
            using (var refMs = new MemoryStream(plainFsb5, writable: false))
            {
                using var out0 = new MemoryStream();
                Assert.True(FmodBankParser.DecodeSubsoundToStream(refMs, refParsed.Subsounds[0], out0).Success);
                refWav0 = out0.ToArray();
                using var out1 = new MemoryStream();
                Assert.True(FmodBankParser.DecodeSubsoundToStream(refMs, refParsed.Subsounds[1], out1).Success);
                refWav1 = out1.ToArray();
            }

            string tempDir = CreateTempDir("fmod_crypto");
            try
            {
                // 1) Standalone encrypted .fsb using standard FMOD BitReversedKeyXor
                byte[] encFsbBitRev = FmodFsb5Cipher.EncryptBytes(plainFsb5, utf8KeyBytes, FmodFsbCipherMode.BitReversedKeyXor);
                string encFsbPath = Path.Combine(tempDir, "bgm_encrypted.fsb");
                File.WriteAllBytes(encFsbPath, encFsbBitRev);

                // 2) RIFF/FEV .bank with alignment prefix + encrypted FSB5 in SND chunk using PlainXor + hex key
                byte[] encFsbPlainXor = FmodFsb5Cipher.EncryptBytes(plainFsb5, hexKeyBytes, FmodFsbCipherMode.PlainXor);
                byte[] encBankBytes = BuildRiffFevBankWithSndPayload(encFsbPlainXor, leadingPadBytes: 16);
                string encBankPath = Path.Combine(tempDir, "sfx_encrypted.bank");
                File.WriteAllBytes(encBankPath, encBankBytes);

                // 3) Fail-closed WITHOUT keys
                var noKeyModule = new FmodAudioModule();
                var noKeyFsbRead = noKeyModule.ReadContainer(ExternalDiscoveryInput.FromFile(encFsbPath, tempDir), ExternalResourceLimits.Default);
                Assert.False(noKeyFsbRead.Success);

                var noKeyBankRead = noKeyModule.ReadContainer(ExternalDiscoveryInput.FromFile(encBankPath, tempDir), ExternalResourceLimits.Default);
                Assert.True(noKeyBankRead.Success);
                Assert.True(noKeyBankRead.Resource!.IsEncrypted);
                var opaqueStream = Assert.Single(noKeyBankRead.Resource.Streams);
                Assert.True(opaqueStream.IsEncrypted);
                Assert.False(opaqueStream.IsDecodable);
                var refusedPrev = noKeyModule.Previewer!.CreatePreview(ExternalDiscoveryInput.FromFile(encBankPath, tempDir), opaqueStream);
                Assert.False(refusedPrev.Success);
                Assert.Contains(refusedPrev.Diagnostics, d => d.Code == "EXT_PREVIEW_PROTECTED");

                // 4) Fail-closed WITH WRONG key
                var wrongProfiles = ExternalMiddlewareKeyProfileSet.Empty.WithFmodFsbKey(new FmodFsbKeyProfile
                {
                    Name = "wrong_key",
                    Pattern = "*",
                    FsbKey = "WrongKey_DefinitelyInvalid",
                    CipherMode = FmodFsbCipherMode.Auto
                });
                var wrongModule = new FmodAudioModule { KeyProfiles = wrongProfiles };
                Assert.False(wrongModule.ReadContainer(ExternalDiscoveryInput.FromFile(encFsbPath, tempDir), ExternalResourceLimits.Default).Success);
                var wrongBankRead = wrongModule.ReadContainer(ExternalDiscoveryInput.FromFile(encBankPath, tempDir), ExternalResourceLimits.Default);
                Assert.True(wrongBankRead.Success);
                Assert.True(wrongBankRead.Resource!.IsEncrypted);
                Assert.False(wrongBankRead.Resource.Streams[0].IsDecodable);
                var wrongPrev = wrongModule.Previewer!.CreatePreview(ExternalDiscoveryInput.FromFile(encBankPath, tempDir), wrongBankRead.Resource.Streams[0]);
                Assert.False(wrongPrev.Success);

                // 5) Scoped key profiles decrypt BOTH containers bit-exactly!
                var validProfiles = ExternalMiddlewareKeyProfileSet.Empty
                    .WithFmodFsbKey(new FmodFsbKeyProfile
                    {
                        Name = "bgm_fsb_profile",
                        Pattern = "bgm_*.fsb",
                        FsbKey = syntheticUtf8Key,
                        CipherMode = FmodFsbCipherMode.BitReversedKeyXor
                    })
                    .WithFmodFsbKey(new FmodFsbKeyProfile
                    {
                        Name = "sfx_bank_profile",
                        Pattern = "sfx_*.bank",
                        FsbKey = "hex:" + Convert.ToHexString(hexKeyBytes),
                        CipherMode = FmodFsbCipherMode.PlainXor
                    });

                var useCases = new ExternalMiddlewareUseCases(keyProfiles: validProfiles);

                // Standalone encrypted .fsb
                var fsbRead = useCases.InspectFile(encFsbPath, tempDir);
                Assert.True(fsbRead.Success, fsbRead.ErrorMessage);
                Assert.False(fsbRead.Resource!.IsEncrypted);
                Assert.Equal(2, fsbRead.Resource.Streams.Count);
                Assert.Equal("lead_pcm", fsbRead.Resource.Streams[0].Name);
                Assert.Equal("drums_ima", fsbRead.Resource.Streams[1].Name);

                var fsbPrev0 = useCases.CreateAudioPreview(fsbRead.Resource, fsbRead.Resource.Streams[0]);
                Assert.True(fsbPrev0.Success, fsbPrev0.ErrorMessage);
                Assert.Equal(refWav0, fsbPrev0.WavBytes);

                var fsbPrev1 = useCases.CreateAudioPreview(fsbRead.Resource, fsbRead.Resource.Streams[1]);
                Assert.True(fsbPrev1.Success, fsbPrev1.ErrorMessage);
                Assert.Equal(refWav1, fsbPrev1.WavBytes);

                // Encrypted RIFF/FEV .bank
                var bankRead = useCases.InspectFile(encBankPath, tempDir);
                Assert.True(bankRead.Success, bankRead.ErrorMessage);
                Assert.False(bankRead.Resource!.IsEncrypted);
                Assert.Equal(2, bankRead.Resource.Streams.Count);

                string bankExportDir = Path.Combine(tempDir, "bank_export");
                var bankExport = useCases.ExportResource(bankRead.Resource, bankExportDir, new ExternalExportOptions { WriteMetadataSidecar = false });
                Assert.True(bankExport.Success, bankExport.ErrorMessage);
                Assert.Equal(2, bankExport.Streams.Count(s => s.Exported));
                Assert.Equal(refWav0, File.ReadAllBytes(bankExport.Streams[0].OutputPath!));
                Assert.Equal(refWav1, File.ReadAllBytes(bankExport.Streams[1].OutputPath!));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public async Task ExternalMiddlewareViewModel_KeyProfilesJsonBindingAndPreviewUnlock_PureMvvm()
        {
            const ulong criKey = 0x0A1B2C3D4E5F6071UL;
            const ushort criSubkey = 0x1357;
            const string fmodKey = "SyntheticMvvmBankKey_99";

            byte[] plainHca = BuildValidSyntheticHca(channels: 2, sampleRate: 48000, frameCount: 4, cipherType: 0);
            byte[] encHca = EncryptHca(plainHca, CriHcaCipher.CipherTypeKeyed, criKey, criSubkey);
            byte[] plainFsb5 = BuildMultiSubsoundPlainFsb5();
            byte[] encBank = BuildRiffFevBankWithSndPayload(
                FmodFsb5Cipher.EncryptBytes(plainFsb5, Encoding.UTF8.GetBytes(fmodKey), FmodFsbCipherMode.BitReversedKeyXor),
                leadingPadBytes: 0);
            var (monoPreSkip, monoPackets) = UnpackOpusFixture(SyntheticOpus440HzMonoBase64);
            byte[] opusWem = BuildWwiseOpusWem(WwiseOpusExtractor.FormatTagOpusWem, 1, 48000, monoPreSkip, monoPackets, null, null);
            byte[] xma2Wem = BuildXma2Wem0166(1, 48000, new[] { BuildValidNonSilentXma2Packet(4), BuildValidNonSilentXma2Packet(4) });

            string tempDir = CreateTempDir("vm_keyprofiles");
            try
            {
                File.WriteAllBytes(Path.Combine(tempDir, "voice_enc.hca"), encHca);
                File.WriteAllBytes(Path.Combine(tempDir, "music_enc.bank"), encBank);
                File.WriteAllBytes(Path.Combine(tempDir, "sfx_opus.wem"), opusWem);
                File.WriteAllBytes(Path.Combine(tempDir, "sfx_xma2.wem"), xma2Wem);

                // JSON key-profile roundtrip & fail-closed validation
                var profileSet = ExternalMiddlewareKeyProfileSet.Empty
                    .WithCriwareHcaKey(new CriwareHcaKeyProfile { Name = "voice_hca", Pattern = "voice_*.hca", KeyCode = criKey, SubKey = criSubkey })
                    .WithFmodFsbKey(new FmodFsbKeyProfile { Name = "music_bank", Pattern = "music_*.bank", FsbKey = fmodKey, CipherMode = FmodFsbCipherMode.BitReversedKeyXor });

                string json = profileSet.ToJson(indented: true);
                Assert.True(ExternalMiddlewareKeyProfileSet.TryLoadFromJson(json, out var reparsed, out string? parseErr), parseErr);
                Assert.NotNull(reparsed);
                Assert.Single(reparsed!.CriwareHcaKeys);
                Assert.Single(reparsed.FmodFsbKeys);
                Assert.Equal(criKey, reparsed.CriwareHcaKeys[0].KeyCode);
                Assert.Equal(criSubkey, reparsed.CriwareHcaKeys[0].SubKey);
                Assert.False(ExternalMiddlewareKeyProfileSet.TryLoadFromJson("{ invalid json", out _, out _));
                Assert.False(ExternalMiddlewareKeyProfileSet.TryLoadFromJson("{\"fmodFsbKeys\":[{\"fsbKey\":\"hex:ZZZ\"}]}", out _, out _));

                using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: tempDir);
                Assert.False(vm.HasActiveKeyProfiles);
                Assert.False(vm.ApplyKeyProfilesCommand.CanExecute(null));

                var report = await vm.ScanAsync();
                Assert.NotNull(report);
                Assert.Equal(4, vm.FilteredResources.Count);

                // 1) Wwise Opus & XMA2 preview directly to real PCM WAV without any key profiles
                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "sfx_opus");
                Assert.True(vm.CanPlaySelectedStream);
                var opusPrev = await vm.PrepareAudioPreviewAsync();
                Assert.True(opusPrev.Success, opusPrev.ErrorMessage);
                Assert.Equal(".wav", opusPrev.SuggestedExtension);
                Assert.True(AnalyzePcm16Wav(opusPrev.WavBytes!, 1, 48000).Rms > 0.30);

                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "sfx_xma2");
                Assert.True(vm.CanPlaySelectedStream);
                var xmaPrev = await vm.PrepareAudioPreviewAsync();
                Assert.True(xmaPrev.Success, xmaPrev.ErrorMessage);
                Assert.Equal(".wav", xmaPrev.SuggestedExtension);
                Assert.True(AnalyzePcm16Wav(xmaPrev.WavBytes!, 1, 48000).Peak > 0.001);

                // 2) Encrypted CRIWARE HCA & FMOD bank strictly refused before applying key profiles
                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "voice_enc");
                Assert.False(vm.CanPlaySelectedStream);
                var refusedHca = await vm.PrepareAudioPreviewAsync();
                Assert.False(refusedHca.Success);

                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "music_enc");
                Assert.False(vm.CanPlaySelectedStream);
                var refusedBank = await vm.PrepareAudioPreviewAsync();
                Assert.False(refusedBank.Success);

                // 3) Apply key profiles via Pure-MVVM command
                vm.KeyProfilesJsonText = json;
                Assert.True(vm.ApplyKeyProfilesCommand.CanExecute(null));
                vm.ApplyKeyProfilesCommand.Execute(null);
                Assert.True(vm.HasActiveKeyProfiles);
                Assert.Equal(2, vm.ActiveKeyProfileEntries.Count);

                // Encrypted FMOD bank now unlocks preview!
                Assert.True(vm.CanPlaySelectedStream);
                var unlockedBankPrev = await vm.PrepareAudioPreviewAsync();
                Assert.True(unlockedBankPrev.Success, unlockedBankPrev.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(unlockedBankPrev.WavBytes!, out _));

                // Encrypted CRIWARE HCA now unlocks preview!
                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "voice_enc");
                Assert.True(vm.CanPlaySelectedStream);
                var unlockedHcaPrev = await vm.PrepareAudioPreviewAsync();
                Assert.True(unlockedHcaPrev.Success, unlockedHcaPrev.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(unlockedHcaPrev.WavBytes!, out _));

                // 4) Rescanning with active key profiles decrypts container metadata cleanly
                var rescan = await vm.ScanAsync();
                Assert.NotNull(rescan);
                var decryptedBankRes = vm.FilteredResources.Single(r => r.DisplayName == "music_enc");
                Assert.False(decryptedBankRes.IsProtected);
                Assert.Equal(2, decryptedBankRes.StreamCount);

                // 5) ClearKeyProfilesCommand re-locks cleanly
                Assert.True(vm.ClearKeyProfilesCommand.CanExecute(null));
                vm.ClearKeyProfilesCommand.Execute(null);
                Assert.False(vm.HasActiveKeyProfiles);
                Assert.Empty(vm.ActiveKeyProfileEntries);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void Benchmarks_AudioCodecsAndEncryptedBanks_VerifyStreamingDisciplineAndWriteJson()
        {
            string tempDir = CreateTempDir("audio_crypto_bench");
            try
            {
                // 1) Wwise Opus PCM Decode benchmark (~4 seconds of real 48 kHz stereo Opus = 200 packets)
                var (stereoPreSkip, baseStereoPackets) = UnpackOpusFixture(SyntheticOpus440HzStereoBase64);
                var benchOpusPackets = new List<byte[]>(208);
                for (int r = 0; r < 13; r++) benchOpusPackets.AddRange(baseStereoPackets);
                byte[] opusWem = BuildWwiseOpusWem(WwiseOpusExtractor.FormatTagOpusWem, 2, 48000, stereoPreSkip, benchOpusPackets, null, null);
                string opusPath = Path.Combine(tempDir, "bench_opus.wem");
                File.WriteAllBytes(opusPath, opusWem);

                // Warmup Opus
                using (var wfs = File.OpenRead(opusPath))
                using (var wdst = new MemoryStream())
                {
                    Assert.True(WwiseOpusPcmDecoder.DecodeToWavStream(wfs, wdst).Success);
                }

                long opusPcmBytes = 0;
                var opusAfter = Measure(() =>
                {
                    string outPath = Path.Combine(tempDir, "bench_opus_out.wav");
                    using var fs = new FileStream(opusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
                    using var dst = new FileStream(outPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536);
                    var res = WwiseOpusPcmDecoder.DecodeToWavStream(fs, dst);
                    Assert.True(res.Success, res.Diagnostic);
                    opusPcmBytes = res.BytesWritten;
                });

                // 2) Wwise XMA2 PCM Decode benchmark (64 packets x 4 frames = 256 frames = ~131008 samples @ 48 kHz)
                byte[] oneXmaPkt = BuildValidNonSilentXma2Packet(4);
                var xmaPackets = new byte[64][];
                for (int i = 0; i < xmaPackets.Length; i++) xmaPackets[i] = oneXmaPkt;
                byte[] xmaWem = BuildXma2Wem0166(1, 48000, xmaPackets);
                string xmaPath = Path.Combine(tempDir, "bench_xma2.wem");
                File.WriteAllBytes(xmaPath, xmaWem);

                using (var wfs = File.OpenRead(xmaPath))
                using (var wdst = new MemoryStream())
                {
                    Assert.True(WwiseXma2PcmDecoder.DecodeToWavStream(wfs, wdst).Success);
                }

                long xmaPcmBytes = 0;
                var xmaAfter = Measure(() =>
                {
                    string outPath = Path.Combine(tempDir, "bench_xma2_out.wav");
                    using var fs = new FileStream(xmaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
                    using var dst = new FileStream(outPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536);
                    var res = WwiseXma2PcmDecoder.DecodeToWavStream(fs, dst);
                    Assert.True(res.Success, res.Diagnostic);
                    xmaPcmBytes = res.BytesWritten;
                });

                // 3) CRIWARE HCA Type 56 + Subkey streaming decode benchmark (1024 frames = ~1.05M stereo samples = ~4 MiB WAV)
                const ulong benchCriKey = 0x13579BDF2468ACE0UL;
                const ushort benchCriSubkey = 0x4C2A;
                byte[] plainLargeHca = BuildValidSyntheticHca(channels: 2, sampleRate: 48000, frameCount: 1024, cipherType: 0);
                byte[] encLargeHca = EncryptHca(plainLargeHca, CriHcaCipher.CipherTypeKeyed, benchCriKey, benchCriSubkey);
                string encHcaPath = Path.Combine(tempDir, "bench_enc.hca");
                File.WriteAllBytes(encHcaPath, encLargeHca);

                // Warmup HCA
                using (var wfs = File.OpenRead(encHcaPath))
                using (var wdst = new MemoryStream())
                {
                    Assert.True(CriHcaDecoder.DecodeToStream(wfs, wdst, benchCriSubkey, benchCriKey).Success);
                }

                // BEFORE (whole-file buffered ReadAllBytes + MemoryStream WAV) vs AFTER (streaming FileStream-to-FileStream)
                string hcaBeforeOut = Path.Combine(tempDir, "bench_hca_before.wav");
                string hcaAfterOut = Path.Combine(tempDir, "bench_hca_after.wav");
                var hcaBefore = Measure(() =>
                {
                    byte[] all = File.ReadAllBytes(encHcaPath);
                    var dec = CriHcaDecoder.DecodeToWav(all, benchCriSubkey, benchCriKey);
                    Assert.True(dec.Success, dec.Diagnostic);
                    File.WriteAllBytes(hcaBeforeOut, dec.WavBytes);
                });
                var hcaAfter = Measure(() =>
                {
                    using var fs = new FileStream(encHcaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
                    using var dst = new FileStream(hcaAfterOut, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536);
                    var dec = CriHcaDecoder.DecodeToStream(fs, dst, benchCriSubkey, benchCriKey);
                    Assert.True(dec.Success, dec.Diagnostic);
                });
                AssertFilesBitExact(hcaBeforeOut, hcaAfterOut);
                double hcaAllocReduction = hcaAfter.AllocatedBytes > 0 ? (double)hcaBefore.AllocatedBytes / hcaAfter.AllocatedBytes : 0.0;
                Assert.True(hcaAfter.AllocatedBytes < hcaBefore.AllocatedBytes / 4,
                    $"Encrypted HCA streaming decode should allocate >4x less than whole-buffer decode (before={hcaBefore.AllocatedBytes:N0}, after={hcaAfter.AllocatedBytes:N0})");

                // 4) FMOD Encrypted .bank (8 MiB PCM16 FSB5) streaming XOR decrypt vs whole-file buffered decrypt
                const string benchFmodKey = "BenchmarkSyntheticFmodKey_8MiB";
                byte[] benchFmodKeyBytes = Encoding.UTF8.GetBytes(benchFmodKey);
                string encBankPath = Path.Combine(tempDir, "bench_enc_8mib.bank");
                WriteLargeEncryptedFmodBank(encBankPath, pcmByteLength: 8 * 1024 * 1024, benchFmodKeyBytes, FmodFsbCipherMode.BitReversedKeyXor);
                long encBankSize = new FileInfo(encBankPath).Length;

                var benchProfiles = ExternalMiddlewareKeyProfileSet.Empty.WithFmodFsbKey(new FmodFsbKeyProfile
                {
                    Name = "bench_fmod",
                    Pattern = "*.bank",
                    FsbKey = benchFmodKey,
                    CipherMode = FmodFsbCipherMode.BitReversedKeyXor
                });
                var fmodModule = new FmodAudioModule { KeyProfiles = benchProfiles };
                var fmodInput = ExternalDiscoveryInput.FromFile(encBankPath, tempDir);

                // Warmup FMOD
                _ = fmodModule.ReadContainer(fmodInput, ExternalResourceLimits.Default);

                string fmodBeforeOut = Path.Combine(tempDir, "bench_fmod_before.wav");
                string fmodAfterDir = Path.Combine(tempDir, "bench_fmod_after");
                var fmodBefore = Measure(() =>
                {
                    byte[] all = File.ReadAllBytes(encBankPath);
                    var parsed = FmodBankParser.Parse(all, ExternalResourceLimits.Default, benchProfiles, "bench_enc_8mib.bank");
                    Assert.True(parsed.IsValid);
                    using var ms = new MemoryStream(all, writable: false);
                    using var outMs = new MemoryStream();
                    var dec = FmodBankParser.DecodeSubsoundToStream(ms, parsed.Subsounds[0], outMs, benchFmodKeyBytes, FmodFsbCipherMode.BitReversedKeyXor);
                    Assert.True(dec.Success, dec.Diagnostic);
                    File.WriteAllBytes(fmodBeforeOut, outMs.ToArray());
                });
                var fmodAfter = Measure(() =>
                {
                    var read = fmodModule.ReadContainer(fmodInput, ExternalResourceLimits.Default);
                    Assert.True(read.Success, read.ErrorMessage);
                    var exp = fmodModule.Exporter!.Export(fmodInput, read.Resource!, fmodAfterDir, new ExternalExportOptions { WriteMetadataSidecar = false, OverwriteExisting = true });
                    Assert.True(exp.Success, exp.ErrorMessage);
                });
                string fmodAfterWav = Directory.EnumerateFiles(fmodAfterDir, "*.wav").Single();
                AssertFilesBitExact(fmodBeforeOut, fmodAfterWav);
                double fmodAllocReduction = fmodAfter.AllocatedBytes > 0 ? (double)fmodBefore.AllocatedBytes / fmodAfter.AllocatedBytes : 0.0;
                Assert.True(fmodAfter.AllocatedBytes < fmodBefore.AllocatedBytes / 10,
                    $"Encrypted FMOD bank streaming decrypt should allocate >10x less than buffered decrypt (before={fmodBefore.AllocatedBytes:N0}, after={fmodAfter.AllocatedBytes:N0})");

                _output.WriteLine($"[Opus PCM 48kHz stereo] output={opusPcmBytes:N0} B | alloc={opusAfter.AllocatedBytes:N0} B | elapsed={opusAfter.ElapsedMs:F2} ms");
                _output.WriteLine($"[XMA2 PCM 48kHz mono]   output={xmaPcmBytes:N0} B | alloc={xmaAfter.AllocatedBytes:N0} B | elapsed={xmaAfter.ElapsedMs:F2} ms");
                _output.WriteLine($"[CRI HCA Type56+Subkey] BEFORE={hcaBefore.AllocatedBytes:N0} B ({hcaBefore.ElapsedMs:F2} ms) | AFTER={hcaAfter.AllocatedBytes:N0} B ({hcaAfter.ElapsedMs:F2} ms) | Reduction={hcaAllocReduction:F1}x");
                _output.WriteLine($"[FMOD Encrypted 8 MiB]  BEFORE={fmodBefore.AllocatedBytes:N0} B ({fmodBefore.ElapsedMs:F2} ms) | AFTER={fmodAfter.AllocatedBytes:N0} B ({fmodAfter.ElapsedMs:F2} ms) | Reduction={fmodAllocReduction:F1}x");

                string? root = TryFindWorktreeRoot();
                if (!string.IsNullOrWhiteSpace(root))
                {
                    string benchDir = Path.Combine(root, "scratch", "benchmarks", "audio-codecs-crypto");
                    Directory.CreateDirectory(benchDir);
                    string benchPath = Path.Combine(benchDir, "benchmarks.json");
                    var reportObj = new
                    {
                        schemaVersion = 1,
                        generatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        runtime = Environment.Version.ToString(),
                        benchmarks = new object[]
                        {
                            new
                            {
                                id = "wwise.opus.pcm_decode",
                                before = new { pcmPreviewSupported = false, format = "OggOpusContainerOnly" },
                                after = new
                                {
                                    pcmPreviewSupported = true,
                                    inputBytes = opusWem.Length,
                                    outputWavBytes = opusPcmBytes,
                                    allocatedBytes = opusAfter.AllocatedBytes,
                                    elapsedMs = Math.Round(opusAfter.ElapsedMs, 2),
                                    throughputMiBPerSec = opusAfter.ElapsedMs > 0 ? Math.Round((opusPcmBytes / (1024.0 * 1024.0)) / (opusAfter.ElapsedMs / 1000.0), 2) : 0.0
                                }
                            },
                            new
                            {
                                id = "wwise.xma2.pcm_decode",
                                before = new { pcmPreviewSupported = false, format = "RiffXma2ContainerOnly" },
                                after = new
                                {
                                    pcmPreviewSupported = true,
                                    inputBytes = xmaWem.Length,
                                    outputWavBytes = xmaPcmBytes,
                                    allocatedBytes = xmaAfter.AllocatedBytes,
                                    elapsedMs = Math.Round(xmaAfter.ElapsedMs, 2),
                                    throughputMiBPerSec = xmaAfter.ElapsedMs > 0 ? Math.Round((xmaPcmBytes / (1024.0 * 1024.0)) / (xmaAfter.ElapsedMs / 1000.0), 2) : 0.0
                                }
                            },
                            new
                            {
                                id = "criware.hca.type56_subkey_streaming_decrypt",
                                inputBytes = encLargeHca.Length,
                                outputWavBytes = new FileInfo(hcaAfterOut).Length,
                                beforeAllocatedBytes = hcaBefore.AllocatedBytes,
                                afterAllocatedBytes = hcaAfter.AllocatedBytes,
                                allocationReductionFactor = Math.Round(hcaAllocReduction, 2),
                                beforeElapsedMs = Math.Round(hcaBefore.ElapsedMs, 2),
                                afterElapsedMs = Math.Round(hcaAfter.ElapsedMs, 2),
                                bitExactParity = true
                            },
                            new
                            {
                                id = "fmod.fsb5.encrypted_bank_8mib_streaming_decrypt",
                                inputBytes = encBankSize,
                                outputWavBytes = new FileInfo(fmodAfterWav).Length,
                                beforeAllocatedBytes = fmodBefore.AllocatedBytes,
                                afterAllocatedBytes = fmodAfter.AllocatedBytes,
                                allocationReductionFactor = Math.Round(fmodAllocReduction, 2),
                                beforeElapsedMs = Math.Round(fmodBefore.ElapsedMs, 2),
                                afterElapsedMs = Math.Round(fmodAfter.ElapsedMs, 2),
                                bitExactParity = true
                            }
                        }
                    };

                    string jsonOut = JsonSerializer.Serialize(reportObj, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(benchPath, jsonOut, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        // Helpers

        private readonly record struct WaveStats(double Rms, double Peak, int ZeroCrossings, double EstimatedFrequencyHz);
        private readonly record struct BenchmarkSample(long AllocatedBytes, double ElapsedMs);

        private static WaveStats AnalyzePcm16Wav(byte[] wav, int channels, int sampleRate)
        {
            Assert.True(wav.Length > 44);
            int dataOffset = FindDataChunkOffset(wav, out int dataLen);
            Assert.True(dataOffset >= 44 && dataLen > 0);
            int sampleFrames = dataLen / (channels * 2);
            double sumSq = 0;
            double peak = 0;
            int zc = 0;
            short prev = 0;
            for (int i = 0; i < sampleFrames; i++)
            {
                short s = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(dataOffset + i * channels * 2, 2));
                double v = s / 32768.0;
                sumSq += v * v;
                double abs = Math.Abs(v);
                if (abs > peak) peak = abs;
                if (i > 0 && ((prev < 0 && s >= 0) || (prev >= 0 && s < 0))) zc++;
                prev = s;
            }

            double rms = Math.Sqrt(sumSq / Math.Max(1, sampleFrames));
            double estHz = sampleFrames > 0 ? (zc / 2.0) / (sampleFrames / (double)sampleRate) : 0.0;
            return new WaveStats(rms, peak, zc, estHz);
        }

        private static int FindDataChunkOffset(byte[] wav, out int dataLen)
        {
            dataLen = 0;
            int pos = 12;
            while (pos + 8 <= wav.Length)
            {
                string fourCc = Encoding.ASCII.GetString(wav, pos, 4);
                int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(pos + 4, 4));
                pos += 8;
                if (fourCc == "data")
                {
                    dataLen = Math.Min(size, wav.Length - pos);
                    return pos;
                }

                pos += size + (size & 1);
            }

            return -1;
        }

        private static (ushort PreSkip, List<byte[]> Packets) UnpackOpusFixture(string base64)
        {
            byte[] raw = Convert.FromBase64String(base64);
            ushort preSkip = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(0, 2));
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(2, 2));
            var list = new List<byte[]>(count);
            int pos = 4;
            for (int i = 0; i < count; i++)
            {
                ushort len = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos, 2));
                pos += 2;
                byte[] pkt = new byte[len];
                Buffer.BlockCopy(raw, pos, pkt, 0, len);
                pos += len;
                list.Add(pkt);
            }

            return (preSkip, list);
        }

        private static byte[] BuildWwiseOpusWem(
            ushort formatTag,
            int channels,
            int sampleRate,
            ushort preSkip,
            List<byte[]> packets,
            uint? loopStart,
            uint? loopEnd)
        {
            using var dataMs = new MemoryStream();
            using var seekMs = new MemoryStream();
            long rawSamples = 0;
            Span<byte> u16 = stackalloc byte[2];
            Span<byte> u32 = stackalloc byte[4];

            foreach (var pkt in packets)
            {
                rawSamples += WwiseOpusExtractor.GetOpusPacketSamples48k(pkt);
                if (formatTag == WwiseOpusExtractor.FormatTagOpusWem)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)pkt.Length);
                    seekMs.Write(u16);
                    dataMs.Write(pkt);
                }
                else if (formatTag == WwiseOpusExtractor.FormatTagOpusNx)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(u32, (uint)pkt.Length);
                    dataMs.Write(u32);
                    BinaryPrimitives.WriteUInt32BigEndian(u32, 0u);
                    dataMs.Write(u32);
                    dataMs.Write(pkt);
                }
                else
                {
                    BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)pkt.Length);
                    dataMs.Write(u16);
                    dataMs.Write(pkt);
                }
            }

            uint audible = (uint)Math.Max(0L, rawSamples - preSkip);
            byte[] fmt = new byte[40];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), formatTag);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 22);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(18, 2), preSkip);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(24, 4), audible);

            var chunks = new List<(string Tag, byte[] Payload)> { ("fmt ", fmt) };
            if (seekMs.Length > 0)
            {
                chunks.Add(("seek", seekMs.ToArray()));
            }

            if (loopStart.HasValue && loopEnd.HasValue)
            {
                byte[] smpl = new byte[60];
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(28, 4), 1u);
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(44, 4), loopStart.Value);
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(48, 4), loopEnd.Value);
                chunks.Add(("smpl", smpl));
            }

            chunks.Add(("data", dataMs.ToArray()));
            return AssembleRiffWave(littleEndian: true, chunks);
        }

        private static byte[] BuildValidNonSilentXma2Packet(int frameCount)
        {
            // Valid XMA2 2048-byte packet with spec-compliant WMA-Pro/XMA2 frame headers and non-zero MDCT coefficients.
            uint prefix20 = ((1u << 22) | (1u << 19) | (88u << 12) | (1u << 11)) >> 3;
            var sb = new StringBuilder(1024);
            sb.Append('1');
            sb.Append("1011000");
            while (sb.Length < 1000) sb.Append("1110");
            string frameTail = sb.ToString(0, 973) + "1";

            byte[] pkt = new byte[WwiseXma2Extractor.PacketSizeBytes];
            var bw = new MsbBitWriter(pkt);
            bw.WriteBits((uint)frameCount, 6);
            bw.WriteBits(0u, 15);
            bw.WriteBits(1u, 3);
            bw.WriteBits(0u, 8);

            for (int f = 0; f < frameCount; f++)
            {
                int frameStart = bw.BitPos;
                bw.WriteBits(0u, 15);
                bw.WriteBits(prefix20, 20);
                for (int i = 0; i < frameTail.Length; i++)
                {
                    bw.WriteBits(frameTail[i] == '1' ? 1u : 0u, 1);
                }

                int frameLen = bw.BitPos - frameStart;
                bw.PatchBits(frameStart, (uint)frameLen, 15);
            }

            bw.WriteBits(0x7FFFu, 15);
            return pkt;
        }

        private static byte[] BuildXma2Wem0166(
            int channels,
            int sampleRate,
            byte[][] packets,
            uint loopBegin = 0,
            uint loopLength = 0)
        {
            byte[] data = new byte[packets.Length * WwiseXma2Extractor.PacketSizeBytes];
            for (int i = 0; i < packets.Length; i++)
            {
                Buffer.BlockCopy(packets[i], 0, data, i * WwiseXma2Extractor.PacketSizeBytes, WwiseXma2Extractor.PacketSizeBytes);
            }

            uint samplesEncoded = (uint)(packets.Length * 4 * 512);
            byte[] fmt = new byte[52];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), WwiseXma2Extractor.FormatTagXma2);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 16000u);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 16);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 34);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(18, 2), (ushort)((channels + 1) / 2));
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(20, 4), channels == 1 ? 4u : 3u);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(24, 4), samplesEncoded);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(28, 4), 2048u);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(32, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(36, 4), samplesEncoded);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(40, 4), loopBegin);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(44, 4), loopLength);
            fmt[48] = loopLength > 0 ? (byte)255 : (byte)0;
            fmt[49] = 4;
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(50, 2), (ushort)packets.Length);

            return AssembleRiffWave(littleEndian: true, new List<(string, byte[])> { ("fmt ", fmt), ("data", data) });
        }

        private static byte[] BuildXma1WithXma2ChunkRifx(int channels, int sampleRate, byte[][] packets)
        {
            byte[] data = new byte[packets.Length * WwiseXma2Extractor.PacketSizeBytes];
            for (int i = 0; i < packets.Length; i++)
            {
                Buffer.BlockCopy(packets[i], 0, data, i * WwiseXma2Extractor.PacketSizeBytes, WwiseXma2Extractor.PacketSizeBytes);
            }

            uint playLen = (uint)(packets.Length * 4 * 512);
            byte[] fmt = new byte[18];
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(0, 2), WwiseXma2Extractor.FormatTagXma1);
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32BigEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(fmt.AsSpan(8, 4), 16000u);
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(12, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(14, 2), 16);

            byte[] xma2 = new byte[34];
            xma2[0] = 4;
            xma2[1] = (byte)((channels + 1) / 2);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(12, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(16, 4), 2048u);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(20, 4), 0u);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(24, 4), playLen);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(28, 4), (uint)packets.Length);
            BinaryPrimitives.WriteUInt16BigEndian(xma2.AsSpan(32, 2), channels == 1 ? (ushort)4 : (ushort)3);

            return AssembleRiffWave(littleEndian: false, new List<(string, byte[])> { ("fmt ", fmt), ("XMA2", xma2), ("data", data) });
        }

        private static byte[] AssembleRiffWave(bool littleEndian, List<(string Tag, byte[] Payload)> chunks)
        {
            long body = 4;
            foreach (var (_, payload) in chunks) body += 8L + payload.Length + (payload.Length & 1);
            using var ms = new MemoryStream((int)(8 + body));
            ms.Write(littleEndian ? "RIFF"u8 : "RIFX"u8);
            WriteU32(ms, (uint)body, littleEndian);
            ms.Write("WAVE"u8);
            foreach (var (tag, payload) in chunks)
            {
                ms.Write(Encoding.ASCII.GetBytes(tag));
                WriteU32(ms, (uint)payload.Length, littleEndian);
                ms.Write(payload);
                if ((payload.Length & 1) != 0) ms.WriteByte(0);
            }

            return ms.ToArray();
        }

        private static byte[] BuildValidSyntheticHca(int channels, int sampleRate, uint frameCount, ushort cipherType)
        {
            int frameSize = Math.Max(256, channels * 256);
            using var hdrMs = new MemoryStream();
            hdrMs.Write("HCA\0"u8);
            WriteU16Be(hdrMs, 0x0200);
            WriteU16Be(hdrMs, 0);

            hdrMs.Write("fmt\0"u8);
            hdrMs.WriteByte((byte)channels);
            hdrMs.WriteByte((byte)((sampleRate >> 16) & 0xFF));
            hdrMs.WriteByte((byte)((sampleRate >> 8) & 0xFF));
            hdrMs.WriteByte((byte)(sampleRate & 0xFF));
            WriteU32Be(hdrMs, frameCount);
            WriteU16Be(hdrMs, 128);
            WriteU16Be(hdrMs, 64);

            hdrMs.Write("comp"u8);
            WriteU16Be(hdrMs, (ushort)frameSize);
            hdrMs.WriteByte(1);
            hdrMs.WriteByte(15);
            hdrMs.WriteByte(1);
            hdrMs.WriteByte(0);
            hdrMs.WriteByte(128);
            hdrMs.WriteByte(64);
            hdrMs.WriteByte(channels == 2 ? (byte)32 : (byte)0);
            hdrMs.WriteByte(8);
            hdrMs.WriteByte(0);
            hdrMs.WriteByte(0);

            hdrMs.Write("ciph"u8);
            WriteU16Be(hdrMs, cipherType);

            hdrMs.Write("rva\0"u8);
            Span<byte> rva = stackalloc byte[4];
            BinaryPrimitives.WriteSingleBigEndian(rva, 1.0f);
            hdrMs.Write(rva);
            WriteU16Be(hdrMs, 0);

            byte[] headerBytes = hdrMs.ToArray();
            ushort headerSize = (ushort)headerBytes.Length;
            BinaryPrimitives.WriteUInt16BigEndian(headerBytes.AsSpan(6, 2), headerSize);
            ushort headerCrc = CriHcaCipher.ComputeCrc16(headerBytes.AsSpan(0, headerSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(headerBytes.AsSpan(headerSize - 2, 2), headerCrc);

            int baseBands = 64;
            int stereoBands = channels == 2 ? 32 : 0;
            int hfrBands = Math.Max(0, 128 - baseBands - stereoBands);
            int hfrGroups = (hfrBands + 7) / 8;

            using var outMs = new MemoryStream(headerSize + (int)frameCount * frameSize);
            outMs.Write(headerBytes);
            for (int f = 0; f < frameCount; f++)
            {
                outMs.Write(BuildValidHcaFrame(channels, frameSize, baseBands, stereoBands, hfrGroups, f));
            }

            return outMs.ToArray();
        }

        private static byte[] BuildValidHcaFrame(int channels, int frameSize, int baseBands, int stereoBands, int hfrGroups, int frameIndex)
        {
            byte[] frame = new byte[frameSize];
            var bw = new MsbBitWriter(frame);
            const int anl = 120;
            const int evalBoundary = 16;
            bw.WriteBits(0xFFFF, 16);
            bw.WriteBits(anl, 9);
            bw.WriteBits(evalBoundary, 7);

            int packedNoise = (anl << 8) - evalBoundary;
            var resolutions = new int[channels][];
            var codedCounts = new int[channels];

            for (int c = 0; c < channels; c++)
            {
                bool isStereoSecondary = stereoBands > 0 && channels == 2 && c == 1;
                int codedCount = isStereoSecondary ? baseBands : baseBands + stereoBands;
                codedCounts[c] = codedCount;

                bw.WriteBits(6, 3);
                int[] sfs = new int[codedCount];
                for (int i = 0; i < codedCount; i++)
                {
                    sfs[i] = i is >= 2 and <= 5 ? 56 : 0;
                    bw.WriteBits((uint)sfs[i], 6);
                }

                if (isStereoSecondary)
                {
                    for (int sf = 0; sf < 8; sf++) bw.WriteBits(6, 4);
                }
                else if (hfrGroups > 0)
                {
                    for (int g = 0; g < hfrGroups; g++) bw.WriteBits(35, 6);
                }

                resolutions[c] = new int[codedCount];
                for (int i = 0; i < codedCount; i++)
                {
                    int sf = sfs[i];
                    int res = 0;
                    if (sf > 0)
                    {
                        int nl = (packedNoise + i) >> 8;
                        int pos = nl + 1 - ((5 * sf) >> 1);
                        if (pos < 0) res = 15;
                        else if (pos < CriHcaTables.ScaleToResolutionCurve.Length) res = CriHcaTables.ScaleToResolutionCurve[pos];
                        res = Math.Clamp(res, 1, 15);
                    }

                    resolutions[c][i] = res;
                }
            }

            for (int sf = 0; sf < 8; sf++)
            {
                for (int c = 0; c < channels; c++)
                {
                    int codedCount = codedCounts[c];
                    for (int i = 0; i < codedCount; i++)
                    {
                        int res = resolutions[c][i];
                        if (res == 0) continue;
                        int amp = res < 8 ? 1 : Math.Max(1, 1 << Math.Max(0, res - 6));
                        int qVal = i == 3 ? (((sf + frameIndex + c) & 1) == 0 ? amp : -amp) : 0;
                        if (res < 8)
                        {
                            bw.WriteBits((uint)CriHcaTables.QuantizeSpectrumValue[res][qVal + 8], CriHcaTables.QuantizeSpectrumBits[res][qVal + 8]);
                        }
                        else
                        {
                            int magBits = CriHcaTables.QuantizedSpectrumMaxBits[res] - 1;
                            bw.WriteBits((uint)Math.Abs(qVal), magBits);
                            if (qVal != 0) bw.WriteBits(qVal < 0 ? 1u : 0u, 1);
                        }
                    }
                }
            }

            ushort crc = CriHcaCipher.ComputeCrc16(frame.AsSpan(0, frameSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(frameSize - 2, 2), crc);
            return frame;
        }

        private static byte[] EncryptHca(byte[] plainHca, ushort cipherType, ulong keyCode, ushort subKey)
        {
            Assert.True(CriHcaInspector.TryInspect(plainHca, 0, out var hdr, out _) && hdr != null);
            byte[] encrypted = (byte[])plainHca.Clone();
            int headerSize = hdr!.HeaderSize;

            int ciphPos = -1;
            for (int i = 8; i + 6 <= headerSize - 2; i++)
            {
                if (encrypted[i] == (byte)'c' && encrypted[i + 1] == (byte)'i' && encrypted[i + 2] == (byte)'p' && encrypted[i + 3] == (byte)'h')
                {
                    ciphPos = i;
                    break;
                }
            }

            Assert.True(ciphPos >= 8);
            BinaryPrimitives.WriteUInt16BigEndian(encrypted.AsSpan(ciphPos + 4, 2), cipherType);
            ushort newHdrCrc = CriHcaCipher.ComputeCrc16(encrypted.AsSpan(0, headerSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(encrypted.AsSpan(headerSize - 2, 2), newHdrCrc);

            byte[] encTable = CriHcaCipher.BuildEncryptionTable(cipherType, keyCode, subKey);
            int frameSize = hdr.FrameSize;
            for (uint f = 0; f < hdr.FrameCount; f++)
            {
                int off = headerSize + (int)f * frameSize;
                CriHcaCipher.EncryptFrameInPlace(encrypted.AsSpan(off, frameSize), encTable);
            }

            return encrypted;
        }

        private static byte[] BuildAfs2Archive(ushort subkey, (uint Id, byte[] Payload)[] entries)
        {
            const ushort alignment = 32;
            int headerLen = 16 + entries.Length * 2 + (entries.Length + 1) * 4;
            int firstOffset = AlignUp(headerLen, alignment);
            var offsets = new int[entries.Length + 1];
            int cursor = firstOffset;
            for (int i = 0; i < entries.Length; i++)
            {
                offsets[i] = cursor;
                cursor = AlignUp(cursor + entries[i].Payload.Length, alignment);
            }

            offsets[entries.Length] = cursor;
            byte[] result = new byte[cursor];
            "AFS2"u8.CopyTo(result);
            result[4] = 2;
            result[5] = 4;
            result[6] = 2;
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8, 4), entries.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12, 2), alignment);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14, 2), subkey);

            int pos = 16;
            for (int i = 0; i < entries.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos, 2), (ushort)entries[i].Id);
                pos += 2;
            }

            for (int i = 0; i <= entries.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(pos, 4), offsets[i]);
                pos += 4;
            }

            for (int i = 0; i < entries.Length; i++)
            {
                Buffer.BlockCopy(entries[i].Payload, 0, result, offsets[i], entries[i].Payload.Length);
            }

            return result;
        }

        private static byte[] BuildMultiSubsoundPlainFsb5()
        {
            // Two PCM16 subsounds (44.1 kHz mono & 48 kHz stereo) inside one FSB5 block
            int samples0 = 1024;
            byte[] pcm0 = BuildSinePcm16(samples0, 44100, channels: 1, freqHz: 440.0);
            int samples1 = 1024;
            byte[] pcm1 = BuildSinePcm16(samples1, 48000, channels: 2, freqHz: 880.0);

            int off0 = 0;
            int off1 = AlignUp(pcm0.Length, 32);
            byte[] dataSection = new byte[off1 + pcm1.Length];
            Buffer.BlockCopy(pcm0, 0, dataSection, off0, pcm0.Length);
            Buffer.BlockCopy(pcm1, 0, dataSection, off1, pcm1.Length);

            byte[] n0 = Encoding.UTF8.GetBytes("lead_pcm\0");
            byte[] n1 = Encoding.UTF8.GetBytes("drums_ima\0");
            int nameTableSize = 8 + n0.Length + n1.Length;
            byte[] nameTable = new byte[nameTableSize];
            BinaryPrimitives.WriteUInt32LittleEndian(nameTable.AsSpan(0, 4), 8u);
            BinaryPrimitives.WriteUInt32LittleEndian(nameTable.AsSpan(4, 4), (uint)(8 + n0.Length));
            n0.CopyTo(nameTable, 8);
            n1.CopyTo(nameTable, 8 + n0.Length);

            byte[] sampleHeaders = new byte[16];
            ulong packed0 = (8UL << 1) | (0UL << 5) | (((ulong)(off0 / 32)) << 7) | ((ulong)samples0 << 34);
            ulong packed1 = (9UL << 1) | (1UL << 5) | (((ulong)(off1 / 32)) << 7) | ((ulong)samples1 << 34);
            BinaryPrimitives.WriteUInt64LittleEndian(sampleHeaders.AsSpan(0, 8), packed0);
            BinaryPrimitives.WriteUInt64LittleEndian(sampleHeaders.AsSpan(8, 8), packed1);

            byte[] fsb = new byte[60 + sampleHeaders.Length + nameTable.Length + dataSection.Length];
            "FSB5"u8.CopyTo(fsb);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(8, 4), 2u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(12, 4), (uint)sampleHeaders.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(16, 4), (uint)nameTable.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(20, 4), (uint)dataSection.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(24, 4), (uint)UnityAudioCodec.Pcm16);

            Buffer.BlockCopy(sampleHeaders, 0, fsb, 60, sampleHeaders.Length);
            Buffer.BlockCopy(nameTable, 0, fsb, 60 + sampleHeaders.Length, nameTable.Length);
            Buffer.BlockCopy(dataSection, 0, fsb, 60 + sampleHeaders.Length + nameTable.Length, dataSection.Length);
            return fsb;
        }

        private static byte[] BuildRiffFevBankWithSndPayload(byte[] fsbPayload, int leadingPadBytes)
        {
            uint sndSize = (uint)(leadingPadBytes + fsbPayload.Length);
            uint riffSize = 4u + 8u + sndSize + (sndSize & 1u);
            using var ms = new MemoryStream((int)(8 + riffSize));
            ms.Write("RIFF"u8);
            WriteU32(ms, riffSize, littleEndian: true);
            ms.Write("FEV "u8);
            ms.Write("SND "u8);
            WriteU32(ms, sndSize, littleEndian: true);
            for (int i = 0; i < leadingPadBytes; i++) ms.WriteByte(0);
            ms.Write(fsbPayload);
            if ((sndSize & 1u) != 0) ms.WriteByte(0);
            return ms.ToArray();
        }

        private static void WriteLargeEncryptedFmodBank(string path, int pcmByteLength, byte[] keyBytes, FmodFsbCipherMode mode)
        {
            uint sampleCount = (uint)(pcmByteLength / 2);
            byte[] nameBytes = Encoding.UTF8.GetBytes("large_enc_pcm\0");
            int nameTableSize = 4 + nameBytes.Length;
            int sampleHeaderSize = 8;

            byte[] fsbHeader = new byte[60 + sampleHeaderSize + nameTableSize];
            "FSB5"u8.CopyTo(fsbHeader);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(12, 4), (uint)sampleHeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(16, 4), (uint)nameTableSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(20, 4), (uint)pcmByteLength);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(24, 4), (uint)UnityAudioCodec.Pcm16);
            ulong packed = (8UL << 1) | (0UL << 5) | (0UL << 7) | ((ulong)sampleCount << 34);
            BinaryPrimitives.WriteUInt64LittleEndian(fsbHeader.AsSpan(60, 8), packed);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(68, 4), 4u);
            nameBytes.CopyTo(fsbHeader, 72);

            uint sndSize = (uint)(fsbHeader.Length + pcmByteLength);
            uint riffSize = 4u + 8u + sndSize;

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            Span<byte> hdr = stackalloc byte[20];
            "RIFF"u8.CopyTo(hdr.Slice(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), riffSize);
            "FEV "u8.CopyTo(hdr.Slice(8, 4));
            "SND "u8.CopyTo(hdr.Slice(12, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), sndSize);
            fs.Write(hdr);

            long fsbPos = 0;
            FmodFsb5Cipher.EncryptInPlace(fsbHeader, keyBytes, mode, baseOffset: fsbPos);
            fs.Write(fsbHeader);
            fsbPos += fsbHeader.Length;

            byte[] plainChunk = BuildSinePcm16(16 * 1024, 44100, channels: 1, freqHz: 440.0);
            byte[] encChunk = new byte[plainChunk.Length];
            int remaining = pcmByteLength;
            while (remaining > 0)
            {
                int toWrite = Math.Min(remaining, plainChunk.Length);
                Buffer.BlockCopy(plainChunk, 0, encChunk, 0, toWrite);
                FmodFsb5Cipher.EncryptInPlace(encChunk.AsSpan(0, toWrite), keyBytes, mode, baseOffset: fsbPos);
                fs.Write(encChunk, 0, toWrite);
                fsbPos += toWrite;
                remaining -= toWrite;
            }
        }

        private static byte[] BuildSinePcm16(int sampleFrames, int sampleRate, int channels, double freqHz)
        {
            byte[] buf = new byte[sampleFrames * channels * 2];
            for (int i = 0; i < sampleFrames; i++)
            {
                short s = (short)Math.Round(Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate) * 18000.0);
                for (int c = 0; c < channels; c++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan((i * channels + c) * 2, 2), s);
                }
            }

            return buf;
        }

        private static BenchmarkSample Measure(Action action)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            action();
            sw.Stop();
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            return new BenchmarkSample(Math.Max(0L, allocAfter - allocBefore), sw.Elapsed.TotalMilliseconds);
        }

        private static void AssertFilesBitExact(string pathA, string pathB)
        {
            Assert.Equal(new FileInfo(pathA).Length, new FileInfo(pathB).Length);
            byte[] hashA;
            byte[] hashB;
            using (var fsA = File.OpenRead(pathA)) hashA = SHA256.HashData(fsA);
            using (var fsB = File.OpenRead(pathB)) hashB = SHA256.HashData(fsB);
            Assert.Equal(hashA, hashB);
        }

        private static string? TryFindWorktreeRoot()
        {
            string? dir = AppContext.BaseDirectory;
            for (int i = 0; i < 12 && !string.IsNullOrWhiteSpace(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "AssetStudio.sln"))) return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }

            return null;
        }

        private static int AlignUp(int value, int alignment) => ((value + alignment - 1) / alignment) * alignment;

        private static void WriteU16Be(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        private static void WriteU32Be(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        private static void WriteU32(Stream s, uint v, bool littleEndian)
        {
            Span<byte> b = stackalloc byte[4];
            if (littleEndian) BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            else BinaryPrimitives.WriteUInt32BigEndian(b, v);
            s.Write(b);
        }

        private static string CreateTempDir(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }

        private sealed class MsbBitWriter
        {
            private readonly byte[] _buf;
            public int BitPos { get; private set; }
            public MsbBitWriter(byte[] buf) => _buf = buf;

            public void WriteBits(uint value, int count)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    if (((value >> i) & 1u) != 0)
                    {
                        _buf[BitPos >> 3] |= (byte)(1 << (7 - (BitPos & 7)));
                    }

                    BitPos++;
                }
            }

            public void PatchBits(int startBit, uint value, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    int bp = startBit + i;
                    byte mask = (byte)(1 << (7 - (bp & 7)));
                    if (((value >> (count - 1 - i)) & 1u) != 0) _buf[bp >> 3] |= mask;
                    else _buf[bp >> 3] &= (byte)~mask;
                }
            }
        }
    }
}
