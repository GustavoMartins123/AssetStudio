#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AssetStudio.Adapters
{
    public sealed record AdapterVersionRange(string? MinUnityVersion = null, string? MaxUnityVersion = null)
    {
        public static AdapterVersionRange Any { get; } = new(null, null);

        public bool Contains(string? unityVersion)
        {
            if (string.IsNullOrWhiteSpace(MinUnityVersion) && string.IsNullOrWhiteSpace(MaxUnityVersion))
            {
                return true;
            }

            if (!TryParseNumericVersion(unityVersion, out var actual))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(MinUnityVersion)
                && TryParseNumericVersion(MinUnityVersion, isUpperBound: false, out var min)
                && Compare(actual, min) < 0)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(MaxUnityVersion)
                && TryParseNumericVersion(MaxUnityVersion, isUpperBound: true, out var max)
                && Compare(actual, max) > 0)
            {
                return false;
            }

            return true;
        }

        private static bool TryParseNumericVersion(string? raw, out (int Major, int Minor, int Patch) version)
            => TryParseNumericVersion(raw, isUpperBound: false, out version);

        private static bool TryParseNumericVersion(string? raw, bool isUpperBound, out (int Major, int Minor, int Patch) version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var match = Regex.Match(raw.Trim(), @"^([0-9]+)\.([0-9]+)(?:\.([0-9]+))?");
            if (!match.Success)
            {
                return false;
            }

            int major = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            int minor = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            int patch = match.Groups[3].Success
                ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)
                : (isUpperBound ? int.MaxValue : 0);
            version = (major, minor, patch);
            return true;
        }

        private static int Compare((int Major, int Minor, int Patch) a, (int Major, int Minor, int Patch) b)
        {
            int c = a.Major.CompareTo(b.Major);
            if (c != 0) return c;
            c = a.Minor.CompareTo(b.Minor);
            return c != 0 ? c : a.Patch.CompareTo(b.Patch);
        }
    }

    /// <summary>
    /// Carries user-supplied keys, tokens, or passphrases for modular variant adapters.
    /// Sensitive values are never emitted by <see cref="ToString"/> and are scrubbed from diagnostics.
    /// </summary>
    public sealed class GameVariantSecretContext
    {
        public string? KeyHex { get; init; }
        public string? KeyUtf8 { get; init; }
        public string? Passphrase { get; init; }
        public string? Token { get; init; }
        public IReadOnlyDictionary<string, string>? CustomSecrets { get; init; }

        public bool HasAnySecret => EnumerateSensitiveValues().Any();

        public IEnumerable<string> EnumerateSensitiveValues()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in CollectRaw())
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                string trimmed = raw.Trim();
                if (seen.Add(trimmed))
                {
                    yield return trimmed;
                }

                byte[] utf8 = Encoding.UTF8.GetBytes(trimmed);
                if (utf8.Length >= 3)
                {
                    string hexLower = Convert.ToHexString(utf8).ToLowerInvariant();
                    if (seen.Add(hexLower)) yield return hexLower;
                    string hexUpper = hexLower.ToUpperInvariant();
                    if (seen.Add(hexUpper)) yield return hexUpper;
                    string b64 = Convert.ToBase64String(utf8);
                    if (seen.Add(b64)) yield return b64;
                }

                if (TryParseHex(trimmed, out var rawBytes) && rawBytes.Length >= 3)
                {
                    string hexLower = Convert.ToHexString(rawBytes).ToLowerInvariant();
                    if (seen.Add(hexLower)) yield return hexLower;
                    string hexUpper = hexLower.ToUpperInvariant();
                    if (seen.Add(hexUpper)) yield return hexUpper;
                    string b64 = Convert.ToBase64String(rawBytes);
                    if (seen.Add(b64)) yield return b64;
                }
            }
        }

        private IEnumerable<string?> CollectRaw()
        {
            yield return KeyHex;
            yield return KeyUtf8;
            yield return Passphrase;
            yield return Token;
            if (CustomSecrets != null)
            {
                foreach (var value in CustomSecrets.Values)
                {
                    yield return value;
                }
            }
        }

        public static bool TryParseHex(string? hex, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(hex))
            {
                return false;
            }

            var cleaned = hex.Trim();
            if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned.Substring(2);
            }

            cleaned = cleaned.Replace(" ", string.Empty).Replace("-", string.Empty);
            if (cleaned.Length == 0 || (cleaned.Length & 1) != 0)
            {
                return false;
            }

            try
            {
                bytes = Convert.FromHexString(cleaned);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        public override string ToString() => "[REDACTED]";
    }

    public static partial class GameVariantSecretRedactor
    {
        public const string RedactedPlaceholder = "[REDACTED]";

        [GeneratedRegex(@"(?i)\b(key|keyHex|keyUtf8|xorKeyHex|passphrase|password|secret|token|iv|ivHex|nonce|nonceHex)\s*[:=]\s*([^\s,;""'\}\]]+)", RegexOptions.CultureInvariant)]
        private static partial Regex KeyValueSecretPattern();

        public static string Redact(string? text, GameVariantSecretContext? secrets)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string result = text;
            if (secrets != null)
            {
                foreach (var secret in secrets.EnumerateSensitiveValues().OrderByDescending(s => s.Length))
                {
                    if (secret.Length < 3)
                    {
                        continue;
                    }

                    result = result.Replace(secret, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase);
                }
            }

            result = KeyValueSecretPattern().Replace(result, $"$1={RedactedPlaceholder}");
            return result;
        }
    }

    public readonly struct GameVariantProbeContext
    {
        public GameVariantProbeContext(string filePath, long fileLength, ReadOnlyMemory<byte> header, bool isPlaintextUnity)
        {
            FilePath = filePath ?? string.Empty;
            FileName = Path.GetFileName(FilePath);
            FileLength = fileLength;
            Header = header;
            IsPlaintextUnity = isPlaintextUnity;
        }

        public string FilePath { get; }
        public string FileName { get; }
        public long FileLength { get; }
        public ReadOnlyMemory<byte> Header { get; }
        public bool IsPlaintextUnity { get; }
    }

    public sealed record GameVariantMatch(bool IsMatch, string Reason, int Confidence = 100)
    {
        public static GameVariantMatch NoMatch(string reason = "Header does not match.") => new(false, reason, 0);
        public static GameVariantMatch Matched(string reason, int confidence = 100) => new(true, reason, confidence);
    }

    public sealed class GameVariantOpenContext
    {
        public GameVariantOpenContext(string filePath, Stream stream, GameVariantSecretContext? secrets = null, string? declaredEngineVersion = null)
        {
            FilePath = filePath ?? string.Empty;
            Stream = stream ?? throw new ArgumentNullException(nameof(stream));
            Secrets = secrets;
            DeclaredEngineVersion = declaredEngineVersion;
        }

        public string FilePath { get; }
        public Stream Stream { get; }
        public GameVariantSecretContext? Secrets { get; }
        public string? DeclaredEngineVersion { get; }
    }

    public sealed record GameVariantAdapterDiagnostic
    {
        public string AdapterId { get; }
        public string AdapterVersion { get; }
        public bool Matched { get; }
        public bool Succeeded { get; }
        public string Summary { get; }
        public string? ErrorMessage { get; }

        public GameVariantAdapterDiagnostic(
            string adapterId,
            string adapterVersion,
            bool matched,
            bool succeeded,
            string summary,
            string? errorMessage = null,
            GameVariantSecretContext? secretsToRedact = null)
        {
            AdapterId = adapterId ?? string.Empty;
            AdapterVersion = adapterVersion ?? string.Empty;
            Matched = matched;
            Succeeded = succeeded;
            Summary = GameVariantSecretRedactor.Redact(summary, secretsToRedact);
            ErrorMessage = errorMessage == null ? null : GameVariantSecretRedactor.Redact(errorMessage, secretsToRedact);
        }
    }

    public class GameVariantAdapterException : IOException
    {
        public string AdapterId { get; }

        public GameVariantAdapterException(string adapterId, string message, GameVariantSecretContext? secrets = null, Exception? innerException = null)
            : base(GameVariantSecretRedactor.Redact(message, secrets), innerException)
        {
            AdapterId = adapterId;
        }
    }

    public sealed class AmbiguousGameVariantAdapterException : GameVariantAdapterException
    {
        public IReadOnlyList<string> MatchingAdapterIds { get; }

        public AmbiguousGameVariantAdapterException(IReadOnlyList<string> matchingAdapterIds)
            : base(
                string.Join(",", matchingAdapterIds),
                $"Ambiguous game variant adapter match at equal priority: {string.Join(", ", matchingAdapterIds)}. Specify an explicit adapter ID.")
        {
            MatchingAdapterIds = matchingAdapterIds;
        }
    }

    /// <summary>
    /// Extensible adapter contract for custom container or variant formats complementing generic decryption profiles.
    /// Implementations stay isolated from standard plaintext Unity inputs unless explicitly configured.
    /// </summary>
    public interface IGameVariantAdapter
    {
        string Id { get; }
        string DisplayName { get; }
        string AdapterVersion { get; }
        AdapterVersionRange SupportedVersions { get; }
        int Priority { get; }
        bool AllowPlaintextUnityOverride => false;

        GameVariantMatch Probe(in GameVariantProbeContext context);
        Stream OpenTransformedStream(GameVariantOpenContext context);
    }
}
