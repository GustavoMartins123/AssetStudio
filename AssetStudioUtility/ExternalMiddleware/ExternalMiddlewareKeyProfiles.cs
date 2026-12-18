#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AssetStudio.ExternalMiddleware
{
    public enum FmodFsbCipherMode
    {
        Auto = 0,
        BitReversedKeyXor = 1,
        PlainXor = 2,
        BitReversedDataXor = 3
    }

    public sealed class CriwareHcaKeyProfile
    {
        public string Name { get; init; } = string.Empty;
        public string? Pattern { get; init; }
        public ulong KeyCode { get; init; }
        public ushort? SubKey { get; init; }
        public ushort? CipherType { get; init; }

        public bool IsScoped => !ExternalMiddlewareKeyPatternMatcher.IsGlobalPattern(Pattern);

        public bool Matches(string? pathOrName) =>
            ExternalMiddlewareKeyPatternMatcher.Matches(Pattern, pathOrName);
    }

    public sealed class FmodFsbKeyProfile
    {
        public string Name { get; init; } = string.Empty;
        public string? Pattern { get; init; }
        public string? FsbKey { get; init; }
        public byte[]? RawKeyBytes { get; init; }
        public FmodFsbCipherMode CipherMode { get; init; } = FmodFsbCipherMode.Auto;

        public bool IsScoped => !ExternalMiddlewareKeyPatternMatcher.IsGlobalPattern(Pattern);

        public bool Matches(string? pathOrName) =>
            ExternalMiddlewareKeyPatternMatcher.Matches(Pattern, pathOrName);

        public bool TryResolveKeyBytes(out byte[] keyBytes, out string? error)
        {
            error = null;
            if (RawKeyBytes != null && RawKeyBytes.Length > 0)
            {
                keyBytes = new byte[RawKeyBytes.Length];
                Buffer.BlockCopy(RawKeyBytes, 0, keyBytes, 0, RawKeyBytes.Length);
                return true;
            }

            if (string.IsNullOrEmpty(FsbKey))
            {
                keyBytes = Array.Empty<byte>();
                error = "FMOD FSB key profile does not contain a non-empty key.";
                return false;
            }

            return ExternalMiddlewareKeyProfileSet.TryParseFmodKeyBytes(FsbKey, out keyBytes, out error);
        }
    }

    public sealed class ExternalMiddlewareKeyProfileSet
    {
        public static ExternalMiddlewareKeyProfileSet Empty { get; } = new();

        private readonly CriwareHcaKeyProfile[] _criwareHcaKeys;
        private readonly FmodFsbKeyProfile[] _fmodFsbKeys;

        public ExternalMiddlewareKeyProfileSet(
            IEnumerable<CriwareHcaKeyProfile>? criwareHcaKeys = null,
            IEnumerable<FmodFsbKeyProfile>? fmodFsbKeys = null)
        {
            _criwareHcaKeys = criwareHcaKeys != null ? criwareHcaKeys.Where(k => k != null).ToArray() : Array.Empty<CriwareHcaKeyProfile>();
            _fmodFsbKeys = fmodFsbKeys != null ? fmodFsbKeys.Where(k => k != null).ToArray() : Array.Empty<FmodFsbKeyProfile>();
        }

        public IReadOnlyList<CriwareHcaKeyProfile> CriwareHcaKeys => _criwareHcaKeys;
        public IReadOnlyList<FmodFsbKeyProfile> FmodFsbKeys => _fmodFsbKeys;
        public bool HasAnyKeys => _criwareHcaKeys.Length > 0 || _fmodFsbKeys.Length > 0;
        public int TotalProfileCount => _criwareHcaKeys.Length + _fmodFsbKeys.Length;

        public ExternalMiddlewareKeyProfileSet WithCriwareHcaKey(CriwareHcaKeyProfile profile)
        {
            if (profile == null)
            {
                throw new ArgumentNullException(nameof(profile));
            }

            var list = new CriwareHcaKeyProfile[_criwareHcaKeys.Length + 1];
            Array.Copy(_criwareHcaKeys, list, _criwareHcaKeys.Length);
            list[_criwareHcaKeys.Length] = profile;
            return new ExternalMiddlewareKeyProfileSet(list, _fmodFsbKeys);
        }

        public ExternalMiddlewareKeyProfileSet WithFmodFsbKey(FmodFsbKeyProfile profile)
        {
            if (profile == null)
            {
                throw new ArgumentNullException(nameof(profile));
            }

            var list = new FmodFsbKeyProfile[_fmodFsbKeys.Length + 1];
            Array.Copy(_fmodFsbKeys, list, _fmodFsbKeys.Length);
            list[_fmodFsbKeys.Length] = profile;
            return new ExternalMiddlewareKeyProfileSet(_criwareHcaKeys, list);
        }

        public ExternalMiddlewareKeyProfileSet Merge(ExternalMiddlewareKeyProfileSet? other)
        {
            if (other == null || !other.HasAnyKeys)
            {
                return this;
            }

            if (!HasAnyKeys)
            {
                return other;
            }

            var cri = new CriwareHcaKeyProfile[_criwareHcaKeys.Length + other._criwareHcaKeys.Length];
            Array.Copy(_criwareHcaKeys, cri, _criwareHcaKeys.Length);
            Array.Copy(other._criwareHcaKeys, 0, cri, _criwareHcaKeys.Length, other._criwareHcaKeys.Length);

            var fmod = new FmodFsbKeyProfile[_fmodFsbKeys.Length + other._fmodFsbKeys.Length];
            Array.Copy(_fmodFsbKeys, fmod, _fmodFsbKeys.Length);
            Array.Copy(other._fmodFsbKeys, 0, fmod, _fmodFsbKeys.Length, other._fmodFsbKeys.Length);

            return new ExternalMiddlewareKeyProfileSet(cri, fmod);
        }

        public IReadOnlyList<CriwareHcaKeyProfile> ResolveCriwareHcaKeys(string? pathOrName)
        {
            if (_criwareHcaKeys.Length == 0)
            {
                return Array.Empty<CriwareHcaKeyProfile>();
            }

            var matches = new List<(CriwareHcaKeyProfile Profile, int Specificity, int Index)>();
            for (int i = 0; i < _criwareHcaKeys.Length; i++)
            {
                var p = _criwareHcaKeys[i];
                if (p.Matches(pathOrName))
                {
                    matches.Add((p, ExternalMiddlewareKeyPatternMatcher.ComputeSpecificity(p.Pattern), i));
                }
            }

            matches.Sort((a, b) =>
            {
                int cmp = b.Specificity.CompareTo(a.Specificity);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });

            var ordered = new CriwareHcaKeyProfile[matches.Count];
            for (int i = 0; i < matches.Count; i++)
            {
                ordered[i] = matches[i].Profile;
            }

            return ordered;
        }

        public CriwareHcaKeyProfile? ResolvePrimaryCriwareHcaKey(string? pathOrName)
        {
            var matches = ResolveCriwareHcaKeys(pathOrName);
            return matches.Count > 0 ? matches[0] : null;
        }

        public IReadOnlyList<FmodFsbKeyProfile> ResolveFmodFsbKeys(string? pathOrName)
        {
            if (_fmodFsbKeys.Length == 0)
            {
                return Array.Empty<FmodFsbKeyProfile>();
            }

            var matches = new List<(FmodFsbKeyProfile Profile, int Specificity, int Index)>();
            for (int i = 0; i < _fmodFsbKeys.Length; i++)
            {
                var p = _fmodFsbKeys[i];
                if (p.Matches(pathOrName))
                {
                    matches.Add((p, ExternalMiddlewareKeyPatternMatcher.ComputeSpecificity(p.Pattern), i));
                }
            }

            matches.Sort((a, b) =>
            {
                int cmp = b.Specificity.CompareTo(a.Specificity);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });

            var ordered = new FmodFsbKeyProfile[matches.Count];
            for (int i = 0; i < matches.Count; i++)
            {
                ordered[i] = matches[i].Profile;
            }

            return ordered;
        }

        public FmodFsbKeyProfile? ResolvePrimaryFmodFsbKey(string? pathOrName)
        {
            var matches = ResolveFmodFsbKeys(pathOrName);
            return matches.Count > 0 ? matches[0] : null;
        }

        public static ExternalMiddlewareKeyProfileSet LoadFromJson(string json)
        {
            if (!TryLoadFromJson(json, out var profileSet, out string? error) || profileSet == null)
            {
                throw new FormatException(error ?? "Failed to parse external middleware key profiles JSON.");
            }

            return profileSet;
        }

        public static bool TryLoadFromFile(string path, out ExternalMiddlewareKeyProfileSet? profileSet, out string? error)
        {
            profileSet = null;
            error = null;

            if (string.IsNullOrWhiteSpace(path))
            {
                error = "Key profiles file path is empty.";
                return false;
            }

            if (!File.Exists(path))
            {
                error = $"Key profiles file does not exist: {path}";
                return false;
            }

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                return TryLoadFromJson(json, out profileSet, out error);
            }
            catch (Exception ex)
            {
                error = $"Failed to read key profiles file: {ex.Message}";
                return false;
            }
        }

        public static bool TryLoadFromJson(string json, out ExternalMiddlewareKeyProfileSet? profileSet, out string? error)
        {
            profileSet = null;
            error = null;

            if (string.IsNullOrWhiteSpace(json))
            {
                error = "Key profiles JSON is empty.";
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });

                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = "Key profiles JSON root must be a JSON object.";
                    return false;
                }

                var criList = new List<CriwareHcaKeyProfile>();
                var fmodList = new List<FmodFsbKeyProfile>();

                if (TryGetPropertyIgnoreCase(root, "criwareHcaKeys", out var criArray) ||
                    TryGetPropertyIgnoreCase(root, "criwareKeys", out criArray) ||
                    TryGetPropertyIgnoreCase(root, "hcaKeys", out criArray))
                {
                    if (criArray.ValueKind != JsonValueKind.Array)
                    {
                        error = "criwareHcaKeys must be a JSON array.";
                        return false;
                    }

                    int idx = 0;
                    foreach (var elem in criArray.EnumerateArray())
                    {
                        if (!TryParseCriwareProfile(elem, idx++, out var profile, out string? elemErr) || profile == null)
                        {
                            error = elemErr;
                            return false;
                        }

                        criList.Add(profile);
                    }
                }

                if (TryGetPropertyIgnoreCase(root, "fmodFsbKeys", out var fmodArray) ||
                    TryGetPropertyIgnoreCase(root, "fmodKeys", out fmodArray) ||
                    TryGetPropertyIgnoreCase(root, "fsbKeys", out fmodArray))
                {
                    if (fmodArray.ValueKind != JsonValueKind.Array)
                    {
                        error = "fmodFsbKeys must be a JSON array.";
                        return false;
                    }

                    int idx = 0;
                    foreach (var elem in fmodArray.EnumerateArray())
                    {
                        if (!TryParseFmodProfile(elem, idx++, out var profile, out string? elemErr) || profile == null)
                        {
                            error = elemErr;
                            return false;
                        }

                        fmodList.Add(profile);
                    }
                }

                // Also accept flat unified "profiles" array with explicit "kind" ("criware_hca" / "fmod_fsb")
                if (TryGetPropertyIgnoreCase(root, "profiles", out var unifiedArray))
                {
                    if (unifiedArray.ValueKind != JsonValueKind.Array)
                    {
                        error = "profiles must be a JSON array.";
                        return false;
                    }

                    int idx = 0;
                    foreach (var elem in unifiedArray.EnumerateArray())
                    {
                        if (elem.ValueKind != JsonValueKind.Object)
                        {
                            error = $"profiles[{idx}] must be a JSON object.";
                            return false;
                        }

                        string? kind = TryGetStringIgnoreCase(elem, "kind") ?? TryGetStringIgnoreCase(elem, "middleware");
                        if (string.Equals(kind, "criware", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(kind, "criware_hca", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(kind, "hca", StringComparison.OrdinalIgnoreCase) ||
                            TryGetPropertyIgnoreCase(elem, "keyCode", out _))
                        {
                            if (!TryParseCriwareProfile(elem, idx, out var criProfile, out string? elemErr) || criProfile == null)
                            {
                                error = elemErr;
                                return false;
                            }

                            criList.Add(criProfile);
                        }
                        else if (string.Equals(kind, "fmod", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(kind, "fmod_fsb", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(kind, "fsb5", StringComparison.OrdinalIgnoreCase) ||
                                 TryGetPropertyIgnoreCase(elem, "fsbKey", out _))
                        {
                            if (!TryParseFmodProfile(elem, idx, out var fmodProfile, out string? elemErr) || fmodProfile == null)
                            {
                                error = elemErr;
                                return false;
                            }

                            fmodList.Add(fmodProfile);
                        }
                        else
                        {
                            error = $"profiles[{idx}] has unrecognized middleware kind '{kind ?? "<missing>"}'.";
                            return false;
                        }

                        idx++;
                    }
                }

                profileSet = new ExternalMiddlewareKeyProfileSet(criList, fmodList);
                return true;
            }
            catch (JsonException jex)
            {
                error = $"Invalid key profiles JSON: {jex.Message}";
                return false;
            }
        }

        public string ToJson(bool indented = true)
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = indented }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", 1);

                writer.WriteStartArray("criwareHcaKeys");
                foreach (var p in _criwareHcaKeys)
                {
                    writer.WriteStartObject();
                    if (!string.IsNullOrEmpty(p.Name))
                    {
                        writer.WriteString("name", p.Name);
                    }

                    if (!string.IsNullOrEmpty(p.Pattern))
                    {
                        writer.WriteString("pattern", p.Pattern);
                    }

                    writer.WriteString("keyCode", $"0x{p.KeyCode:X16}");
                    if (p.SubKey.HasValue)
                    {
                        writer.WriteString("subKey", $"0x{p.SubKey.Value:X4}");
                    }

                    if (p.CipherType.HasValue)
                    {
                        writer.WriteNumber("cipherType", p.CipherType.Value);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();

                writer.WriteStartArray("fmodFsbKeys");
                foreach (var p in _fmodFsbKeys)
                {
                    writer.WriteStartObject();
                    if (!string.IsNullOrEmpty(p.Name))
                    {
                        writer.WriteString("name", p.Name);
                    }

                    if (!string.IsNullOrEmpty(p.Pattern))
                    {
                        writer.WriteString("pattern", p.Pattern);
                    }

                    if (!string.IsNullOrEmpty(p.FsbKey))
                    {
                        writer.WriteString("fsbKey", p.FsbKey);
                    }
                    else if (p.RawKeyBytes != null && p.RawKeyBytes.Length > 0)
                    {
                        writer.WriteString("fsbKey", "hex:" + Convert.ToHexString(p.RawKeyBytes));
                    }

                    writer.WriteString("cipherMode", p.CipherMode.ToString());
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static bool TryParseUInt64Key(string? text, out ulong key)
        {
            key = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string trimmed = text.Trim().Replace("_", string.Empty, StringComparison.Ordinal);
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out key);
            }

            if (ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out key))
            {
                return true;
            }

            bool hasHexLetter = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if ((c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))
                {
                    hasHexLetter = true;
                    break;
                }
            }

            if (hasHexLetter)
            {
                return ulong.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out key);
            }

            return false;
        }

        public static bool TryParseUInt16Subkey(string? text, out ushort subkey)
        {
            subkey = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string trimmed = text.Trim().Replace("_", string.Empty, StringComparison.Ordinal);
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ushort.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out subkey);
            }

            if (ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out subkey))
            {
                return true;
            }

            bool hasHexLetter = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if ((c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))
                {
                    hasHexLetter = true;
                    break;
                }
            }

            if (hasHexLetter)
            {
                return ushort.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out subkey);
            }

            return false;
        }

        public static bool TryParseFmodKeyBytes(string? text, out byte[] keyBytes, out string? error)
        {
            keyBytes = Array.Empty<byte>();
            error = null;

            if (string.IsNullOrEmpty(text))
            {
                error = "FMOD FSB decryption key is empty.";
                return false;
            }

            bool explicitHex = false;
            ReadOnlySpan<char> hexPayload = default;
            if (text.StartsWith("hex:", StringComparison.OrdinalIgnoreCase))
            {
                explicitHex = true;
                hexPayload = text.AsSpan(4);
            }
            else if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                explicitHex = true;
                hexPayload = text.AsSpan(2);
            }

            if (explicitHex)
            {
                var cleaned = new StringBuilder(hexPayload.Length);
                for (int i = 0; i < hexPayload.Length; i++)
                {
                    char c = hexPayload[i];
                    if (char.IsWhiteSpace(c) || c == '-' || c == '_' || c == ':')
                    {
                        continue;
                    }

                    cleaned.Append(c);
                }

                if (cleaned.Length == 0 || (cleaned.Length & 1) != 0)
                {
                    error = "Hex-encoded FMOD FSB key must contain an even, non-zero number of hexadecimal characters.";
                    return false;
                }

                string hexStr = cleaned.ToString();
                try
                {
                    keyBytes = Convert.FromHexString(hexStr);
                    return keyBytes.Length > 0;
                }
                catch (FormatException)
                {
                    error = "Hex-encoded FMOD FSB key contains invalid hexadecimal characters.";
                    return false;
                }
            }

            keyBytes = Encoding.UTF8.GetBytes(text);
            if (keyBytes.Length == 0)
            {
                error = "FMOD FSB decryption key is empty.";
                return false;
            }

            return true;
        }

        private static bool TryParseCriwareProfile(JsonElement elem, int index, out CriwareHcaKeyProfile? profile, out string? error)
        {
            profile = null;
            error = null;

            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"criwareHcaKeys[{index}] must be a JSON object.";
                return false;
            }

            string name = TryGetStringIgnoreCase(elem, "name") ?? $"criware_hca_{index}";
            string? pattern = TryGetStringIgnoreCase(elem, "pattern") ?? TryGetStringIgnoreCase(elem, "filePattern");

            ushort? cipherType = null;
            if (TryGetPropertyIgnoreCase(elem, "cipherType", out var cipherProp) && cipherProp.ValueKind != JsonValueKind.Null)
            {
                if (cipherProp.ValueKind == JsonValueKind.Number && cipherProp.TryGetUInt16(out ushort ctNum))
                {
                    cipherType = ctNum;
                }
                else if (cipherProp.ValueKind == JsonValueKind.String && TryParseUInt16Subkey(cipherProp.GetString(), out ushort ctStr))
                {
                    cipherType = ctStr;
                }
                else
                {
                    error = $"criwareHcaKeys[{index}].cipherType is not a valid 16-bit integer.";
                    return false;
                }
            }

            ulong keyCode = 0;
            bool hasKeyCode = TryGetPropertyIgnoreCase(elem, "keyCode", out var keyProp) ||
                              TryGetPropertyIgnoreCase(elem, "key", out keyProp);
            if (hasKeyCode && keyProp.ValueKind != JsonValueKind.Null)
            {
                if (keyProp.ValueKind == JsonValueKind.Number && keyProp.TryGetUInt64(out ulong numVal))
                {
                    keyCode = numVal;
                }
                else if (keyProp.ValueKind == JsonValueKind.String && TryParseUInt64Key(keyProp.GetString(), out ulong strVal))
                {
                    keyCode = strVal;
                }
                else
                {
                    error = $"criwareHcaKeys[{index}].keyCode is not a valid 64-bit unsigned key.";
                    return false;
                }
            }
            else if (cipherType != 1)
            {
                error = $"criwareHcaKeys[{index}] requires 'keyCode' (or 'cipherType': 1).";
                return false;
            }

            ushort? subKey = null;
            if (TryGetPropertyIgnoreCase(elem, "subKey", out var subProp) && subProp.ValueKind != JsonValueKind.Null)
            {
                if (subProp.ValueKind == JsonValueKind.Number && subProp.TryGetUInt16(out ushort subNum))
                {
                    subKey = subNum;
                }
                else if (subProp.ValueKind == JsonValueKind.String)
                {
                    string? rawSub = subProp.GetString();
                    if (!string.IsNullOrWhiteSpace(rawSub))
                    {
                        if (!TryParseUInt16Subkey(rawSub, out ushort subStr))
                        {
                            error = $"criwareHcaKeys[{index}].subKey is not a valid 16-bit unsigned integer.";
                            return false;
                        }

                        subKey = subStr;
                    }
                }
                else
                {
                    error = $"criwareHcaKeys[{index}].subKey is not a valid 16-bit unsigned integer.";
                    return false;
                }
            }

            profile = new CriwareHcaKeyProfile
            {
                Name = name,
                Pattern = pattern,
                KeyCode = keyCode,
                SubKey = subKey,
                CipherType = cipherType
            };
            return true;
        }

        private static bool TryParseFmodProfile(JsonElement elem, int index, out FmodFsbKeyProfile? profile, out string? error)
        {
            profile = null;
            error = null;

            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"fmodFsbKeys[{index}] must be a JSON object.";
                return false;
            }

            string name = TryGetStringIgnoreCase(elem, "name") ?? $"fmod_fsb_{index}";
            string? pattern = TryGetStringIgnoreCase(elem, "pattern") ?? TryGetStringIgnoreCase(elem, "filePattern");
            string? fsbKey = TryGetStringIgnoreCase(elem, "fsbKey") ?? TryGetStringIgnoreCase(elem, "key");

            if (string.IsNullOrEmpty(fsbKey))
            {
                error = $"fmodFsbKeys[{index}] requires a non-empty 'fsbKey' string.";
                return false;
            }

            if (!TryParseFmodKeyBytes(fsbKey, out _, out string? keyErr))
            {
                error = $"fmodFsbKeys[{index}].fsbKey: {keyErr}";
                return false;
            }

            FmodFsbCipherMode cipherMode = FmodFsbCipherMode.Auto;
            if (TryGetPropertyIgnoreCase(elem, "cipherMode", out var modeProp) && modeProp.ValueKind != JsonValueKind.Null)
            {
                if (modeProp.ValueKind == JsonValueKind.String)
                {
                    string modeStr = (modeProp.GetString() ?? string.Empty).Trim();
                    if (string.Equals(modeStr, "auto", StringComparison.OrdinalIgnoreCase))
                    {
                        cipherMode = FmodFsbCipherMode.Auto;
                    }
                    else if (string.Equals(modeStr, "bitReversedKeyXor", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(modeStr, "bit_reversed_key_xor", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(modeStr, "fsb5", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(modeStr, "fmod", StringComparison.OrdinalIgnoreCase))
                    {
                        cipherMode = FmodFsbCipherMode.BitReversedKeyXor;
                    }
                    else if (string.Equals(modeStr, "plainXor", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(modeStr, "plain_xor", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(modeStr, "xor", StringComparison.OrdinalIgnoreCase))
                    {
                        cipherMode = FmodFsbCipherMode.PlainXor;
                    }
                    else if (string.Equals(modeStr, "bitReversedDataXor", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(modeStr, "bit_reversed_data_xor", StringComparison.OrdinalIgnoreCase))
                    {
                        cipherMode = FmodFsbCipherMode.BitReversedDataXor;
                    }
                    else
                    {
                        error = $"fmodFsbKeys[{index}].cipherMode '{modeStr}' is not supported.";
                        return false;
                    }
                }
                else if (modeProp.ValueKind == JsonValueKind.Number && modeProp.TryGetInt32(out int modeInt) && Enum.IsDefined(typeof(FmodFsbCipherMode), modeInt))
                {
                    cipherMode = (FmodFsbCipherMode)modeInt;
                }
                else
                {
                    error = $"fmodFsbKeys[{index}].cipherMode is invalid.";
                    return false;
                }
            }

            profile = new FmodFsbKeyProfile
            {
                Name = name,
                Pattern = pattern,
                FsbKey = fsbKey,
                CipherMode = cipherMode
            };
            return true;
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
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

            value = default;
            return false;
        }

        private static string? TryGetStringIgnoreCase(JsonElement obj, string name)
        {
            if (TryGetPropertyIgnoreCase(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }

            return null;
        }
    }

    internal static class ExternalMiddlewareKeyPatternMatcher
    {
        public static bool IsGlobalPattern(string? pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                return true;
            }

            string trimmed = pattern.Trim();
            return trimmed == "*" || trimmed == "**" || trimmed == "*.*";
        }

        public static int ComputeSpecificity(string? pattern)
        {
            if (IsGlobalPattern(pattern))
            {
                return 0;
            }

            string trimmed = pattern!.Trim();
            int literalChars = 0;
            bool hasPathSep = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c == '/' || c == '\\')
                {
                    hasPathSep = true;
                }
                else if (c != '*' && c != '?')
                {
                    literalChars++;
                }
            }

            return 100 + literalChars + (hasPathSep ? 50 : 0);
        }

        public static bool Matches(string? pattern, string? pathOrName)
        {
            if (IsGlobalPattern(pattern))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(pathOrName))
            {
                return false;
            }

            string normalizedPattern = pattern!.Trim().Replace('\\', '/');
            string normalizedTarget = pathOrName.Trim().Replace('\\', '/');
            string fileName = Path.GetFileName(normalizedTarget);

            if (normalizedPattern.Contains('/'))
            {
                if (WildcardMatch(normalizedPattern, normalizedTarget))
                {
                    return true;
                }

                // Also allow suffix path match (e.g. "audio/*.awb" against "C:/game/audio/bgm.awb")
                return WildcardMatch("*/" + normalizedPattern.TrimStart('/'), normalizedTarget);
            }

            return WildcardMatch(normalizedPattern, fileName) || WildcardMatch(normalizedPattern, normalizedTarget);
        }

        private static bool WildcardMatch(string pattern, string text)
        {
            int p = 0;
            int t = 0;
            int starIdx = -1;
            int matchIdx = 0;

            while (t < text.Length)
            {
                if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
                {
                    p++;
                    t++;
                }
                else if (p < pattern.Length && pattern[p] == '*')
                {
                    starIdx = p;
                    matchIdx = t;
                    p++;
                }
                else if (starIdx != -1)
                {
                    p = starIdx + 1;
                    matchIdx++;
                    t = matchIdx;
                }
                else
                {
                    return false;
                }
            }

            while (p < pattern.Length && pattern[p] == '*')
            {
                p++;
            }

            return p == pattern.Length;
        }
    }
}
