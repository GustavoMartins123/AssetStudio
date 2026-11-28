#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AssetStudio.Adapters
{
    /// <summary>
    /// Generic adapter for custom container envelopes carrying an explicit magic header and fixed payload offset.
    /// </summary>
    public sealed class CustomMagicEnvelopeAdapter : IGameVariantAdapter
    {
        private readonly byte[] magic;
        private readonly int payloadOffset;
        private readonly byte? requiredVersionByte;
        private readonly int versionByteOffset;

        public CustomMagicEnvelopeAdapter(
            string id,
            string displayName,
            byte[] magic,
            int payloadOffset,
            string adapterVersion = "1.0.0",
            AdapterVersionRange? supportedVersions = null,
            int priority = 100,
            byte? requiredVersionByte = null,
            int versionByteOffset = -1)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Id required.", nameof(id));
            if (magic == null || magic.Length == 0) throw new ArgumentException("Magic bytes required.", nameof(magic));
            if (payloadOffset < magic.Length) throw new ArgumentOutOfRangeException(nameof(payloadOffset));

            Id = id;
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? id : displayName;
            this.magic = (byte[])magic.Clone();
            this.payloadOffset = payloadOffset;
            AdapterVersion = adapterVersion;
            SupportedVersions = supportedVersions ?? AdapterVersionRange.Any;
            Priority = priority;
            this.requiredVersionByte = requiredVersionByte;
            this.versionByteOffset = versionByteOffset >= 0 ? versionByteOffset : magic.Length;
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string AdapterVersion { get; }
        public AdapterVersionRange SupportedVersions { get; }
        public int Priority { get; }

        public GameVariantMatch Probe(in GameVariantProbeContext context)
        {
            if (context.IsPlaintextUnity || context.FileLength <= payloadOffset || context.Header.Length < payloadOffset)
            {
                return GameVariantMatch.NoMatch("Stream is too short or already plaintext Unity.");
            }

            var span = context.Header.Span;
            if (!span.Slice(0, magic.Length).SequenceEqual(magic))
            {
                return GameVariantMatch.NoMatch("Custom magic prefix mismatch.");
            }

            if (requiredVersionByte.HasValue && (versionByteOffset >= span.Length || span[versionByteOffset] != requiredVersionByte.Value))
            {
                return GameVariantMatch.NoMatch($"Envelope version mismatch at offset {versionByteOffset}.");
            }

            return GameVariantMatch.Matched($"Matched {magic.Length}-byte envelope header (payload offset {payloadOffset}).");
        }

        public Stream OpenTransformedStream(GameVariantOpenContext context)
        {
            if (context.Stream.Length <= payloadOffset)
            {
                throw new GameVariantAdapterException(Id, $"Envelope truncated: length {context.Stream.Length} <= payloadOffset {payloadOffset}.", context.Secrets);
            }

            var sub = new SubStream(context.Stream, payloadOffset, context.Stream.Length - payloadOffset, leaveOpen: false);
            return new FingerprintedAdapterStream(sub, $"adapter:{Id}:v{AdapterVersion}:offset={payloadOffset}");
        }
    }

    /// <summary>
    /// Generic adapter for variant envelopes whose leading header bytes are XOR-masked with a SHA-256 keystream
    /// derived from user-supplied secret material. Secrets are never exposed in diagnostics or cache fingerprints.
    /// </summary>
    public sealed class KeyedHeaderMaskVariantAdapter : IGameVariantAdapter
    {
        private readonly byte[] magic;
        private readonly int payloadOffset;
        private readonly int maskedHeaderLength;

        public KeyedHeaderMaskVariantAdapter(
            string id,
            string displayName,
            byte[] magic,
            int payloadOffset,
            int maskedHeaderLength = 256,
            string adapterVersion = "1.0.0",
            AdapterVersionRange? supportedVersions = null,
            int priority = 110)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Id required.", nameof(id));
            if (magic == null || magic.Length == 0) throw new ArgumentException("Magic bytes required.", nameof(magic));
            if (payloadOffset < magic.Length) throw new ArgumentOutOfRangeException(nameof(payloadOffset));
            if (maskedHeaderLength <= 0 || maskedHeaderLength > 65536) throw new ArgumentOutOfRangeException(nameof(maskedHeaderLength));

            Id = id;
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? id : displayName;
            this.magic = (byte[])magic.Clone();
            this.payloadOffset = payloadOffset;
            this.maskedHeaderLength = maskedHeaderLength;
            AdapterVersion = adapterVersion;
            SupportedVersions = supportedVersions ?? AdapterVersionRange.Any;
            Priority = priority;
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string AdapterVersion { get; }
        public AdapterVersionRange SupportedVersions { get; }
        public int Priority { get; }

        public GameVariantMatch Probe(in GameVariantProbeContext context)
        {
            if (context.IsPlaintextUnity || context.FileLength <= payloadOffset || context.Header.Length < magic.Length)
            {
                return GameVariantMatch.NoMatch();
            }

            return context.Header.Span.Slice(0, magic.Length).SequenceEqual(magic)
                ? GameVariantMatch.Matched($"Matched keyed header-mask envelope (offset {payloadOffset}, mask {maskedHeaderLength}B).")
                : GameVariantMatch.NoMatch();
        }

        public Stream OpenTransformedStream(GameVariantOpenContext context)
        {
            byte[] keyBytes = ResolveKeyMaterial(context.Secrets);
            if (keyBytes.Length == 0)
            {
                throw new GameVariantAdapterException(Id, $"Adapter '{Id}' requires key material in GameVariantSecretContext.", context.Secrets);
            }

            if (context.Stream.Length <= payloadOffset)
            {
                throw new GameVariantAdapterException(Id, $"Envelope truncated: length {context.Stream.Length} <= payloadOffset {payloadOffset}.", context.Secrets);
            }

            byte[] mask = DeriveHeaderMask(keyBytes, maskedHeaderLength);
            string keyHashPrefix = Convert.ToHexString(SHA256.HashData(mask)).Substring(0, 16).ToLowerInvariant();
            var inner = new SubStream(context.Stream, payloadOffset, context.Stream.Length - payloadOffset, leaveOpen: false);
            var unmasked = new HeaderMaskStream(inner, mask);
            return new FingerprintedAdapterStream(unmasked, $"adapter:{Id}:v{AdapterVersion}:mask={keyHashPrefix}");
        }

        public static byte[] DeriveHeaderMask(byte[] keyBytes, int length)
        {
            var mask = new byte[length];
            int offset = 0;
            uint counter = 0;
            while (offset < length)
            {
                byte[] input = new byte[keyBytes.Length + 4];
                keyBytes.CopyTo(input, 0);
                input[keyBytes.Length] = (byte)(counter & 0xFF);
                input[keyBytes.Length + 1] = (byte)((counter >> 8) & 0xFF);
                input[keyBytes.Length + 2] = (byte)((counter >> 16) & 0xFF);
                input[keyBytes.Length + 3] = (byte)((counter >> 24) & 0xFF);
                byte[] block = SHA256.HashData(input);
                int copy = Math.Min(block.Length, length - offset);
                Buffer.BlockCopy(block, 0, mask, offset, copy);
                offset += copy;
                counter++;
            }

            return mask;
        }

        private static byte[] ResolveKeyMaterial(GameVariantSecretContext? secrets)
        {
            if (secrets == null) return Array.Empty<byte>();
            if (GameVariantSecretContext.TryParseHex(secrets.KeyHex, out var hexBytes)) return hexBytes;
            if (!string.IsNullOrEmpty(secrets.KeyUtf8)) return Encoding.UTF8.GetBytes(secrets.KeyUtf8);
            if (!string.IsNullOrEmpty(secrets.Passphrase)) return Encoding.UTF8.GetBytes(secrets.Passphrase);
            if (!string.IsNullOrEmpty(secrets.Token)) return Encoding.UTF8.GetBytes(secrets.Token);
            return Array.Empty<byte>();
        }
    }

    /// <summary>
    /// Wraps a declarative <see cref="DecryptionProfile"/> into the modular adapter registry with
    /// explicit engine-version bounds and redacted diagnostics.
    /// </summary>
    public sealed class VersionedDecryptionProfileAdapter : IGameVariantAdapter
    {
        private readonly DecryptionProfile profile;

        public VersionedDecryptionProfileAdapter(
            DecryptionProfile profile,
            AdapterVersionRange? supportedVersions = null,
            string adapterVersion = "1.0.0",
            int priority = 120)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (!profile.Validate(out var error))
            {
                throw new ArgumentException($"Invalid DecryptionProfile: {error}", nameof(profile));
            }

            this.profile = profile.Clone();
            this.profile.Enabled = true;
            this.profile.ValidateUnityHeader = true;
            Id = string.IsNullOrWhiteSpace(this.profile.Id) ? "profile-adapter" : this.profile.Id;
            DisplayName = string.IsNullOrWhiteSpace(this.profile.Description) ? Id : this.profile.Description!;
            AdapterVersion = adapterVersion;
            SupportedVersions = supportedVersions ?? AdapterVersionRange.Any;
            Priority = priority;
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string AdapterVersion { get; }
        public AdapterVersionRange SupportedVersions { get; }
        public int Priority { get; }

        public GameVariantMatch Probe(in GameVariantProbeContext context)
        {
            if (context.IsPlaintextUnity)
            {
                return GameVariantMatch.NoMatch();
            }

            if (!string.IsNullOrWhiteSpace(profile.MagicHex)
                && GameVariantSecretContext.TryParseHex(profile.MagicHex, out var magic))
            {
                int offset = Math.Max(0, profile.MagicOffset);
                if (context.Header.Length < offset + magic.Length
                    || !context.Header.Span.Slice(offset, magic.Length).SequenceEqual(magic))
                {
                    return GameVariantMatch.NoMatch("Profile magic mismatch.");
                }
            }

            return GameVariantMatch.Matched($"Matched versioned profile adapter '{Id}'.", confidence: 80);
        }

        public Stream OpenTransformedStream(GameVariantOpenContext context)
        {
            var provider = new DeclarativeProfileTransformProvider(() => new[] { profile });
            int probeLen = (int)Math.Min(256, context.Stream.Length);
            byte[] header = new byte[probeLen];
            long pos = context.Stream.Position;
            int read = context.Stream.Read(header, 0, probeLen);
            context.Stream.Position = pos;
            var transformed = provider.TryTransform(context.Stream, context.FilePath, header.AsSpan(0, read));
            if (transformed == null)
            {
                throw new GameVariantAdapterException(Id, $"Profile adapter '{Id}' could not decrypt input into a valid Unity stream.", context.Secrets);
            }

            return transformed;
        }
    }

    internal sealed class FingerprintedAdapterStream : Stream, IDecryptionFingerprintSource
    {
        private readonly Stream inner;

        public FingerprintedAdapterStream(Stream inner, string decryptionFingerprint)
        {
            this.inner = inner;
            DecryptionFingerprint = decryptionFingerprint;
        }

        public string DecryptionFingerprint { get; }
        public string GetFingerprint() => DecryptionFingerprint;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
