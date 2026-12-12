#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.ExternalMiddleware.Auxiliary
{
    /// <summary>
    /// Pure-C# inspector and deterministic exporter for localization catalogs commonly shipped
    /// alongside Unity projects: GNU Gettext binary (.mo), Gettext text (.po), RFC 4180 CSV/TSV
    /// tables, and ARB/JSON string catalogs. Enforces strict UTF-8 text validation so binary files
    /// are never misclassified or silently corrupted.
    /// </summary>
    public static class LocalizationTableParser
    {
        public const uint GettextMoMagicLittleEndian = 0x950412DEu;
        public const uint GettextMoMagicBigEndian = 0xDE120495u;

        private static readonly JsonSerializerOptions DeterministicJsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static bool IsGettextMoHeader(ReadOnlySpan<byte> header, out bool isBigEndian)
        {
            isBigEndian = false;
            if (header.Length < 4)
            {
                return false;
            }

            uint magicLe = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (magicLe == GettextMoMagicLittleEndian)
            {
                isBigEndian = false;
                return true;
            }

            if (magicLe == GettextMoMagicBigEndian)
            {
                isBigEndian = true;
                return true;
            }

            return false;
        }

        public static bool TryParseGettextMo(
            ReadOnlySpan<byte> data,
            ExternalResourceLimits? limits,
            string? contextName,
            out LocalizationTableSummary? summary,
            out string? error)
        {
            summary = null;
            error = null;
            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(data.Length, contextName);

            if (data.Length < 28)
            {
                error = "Gettext .mo header is truncated (requires at least 28 bytes).";
                return false;
            }

            if (!IsGettextMoHeader(data, out bool isBigEndian))
            {
                error = "Invalid Gettext .mo magic number.";
                return false;
            }

            uint revision = ReadUInt32(data.Slice(4, 4), isBigEndian);
            uint stringCount = ReadUInt32(data.Slice(8, 4), isBigEndian);
            uint origTableOffset = ReadUInt32(data.Slice(12, 4), isBigEndian);
            uint transTableOffset = ReadUInt32(data.Slice(16, 4), isBigEndian);
            uint hashTableSize = ReadUInt32(data.Slice(20, 4), isBigEndian);
            uint hashTableOffset = ReadUInt32(data.Slice(24, 4), isBigEndian);

            uint majorRev = revision >> 16;
            uint minorRev = revision & 0xFFFFu;
            if (majorRev > 1)
            {
                error = $"Unsupported Gettext .mo major revision {majorRev}.{minorRev}.";
                return false;
            }

            limits.EnsureWithinEntryLimit(stringCount, contextName);

            long tableByteLength = (long)stringCount * 8L;
            if ((long)origTableOffset + tableByteLength > data.Length
                || (long)transTableOffset + tableByteLength > data.Length)
            {
                error = "Gettext .mo string descriptor tables extend past end of file.";
                return false;
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["endianness"] = isBigEndian ? "big-endian" : "little-endian",
                ["formatRevision"] = $"{majorRev}.{minorRev}",
                ["hashTableSize"] = hashTableSize.ToString(CultureInfo.InvariantCulture),
                ["hashTableOffset"] = hashTableOffset.ToString(CultureInfo.InvariantCulture)
            };

            string? locale = null;
            var entries = new List<LocalizationEntry>((int)stringCount);
            var diagnostics = new List<ExternalDiagnostic>();
            Encoding textEncoding = Encoding.UTF8;

            // Pass 1: inspect header entry (msgid == "") if present to learn Language/charset.
            int headerEntryIndex = -1;
            for (int i = 0; i < (int)stringCount; i++)
            {
                int origDescOff = (int)origTableOffset + (i * 8);
                uint origLen = ReadUInt32(data.Slice(origDescOff, 4), isBigEndian);
                uint origOff = ReadUInt32(data.Slice(origDescOff + 4, 4), isBigEndian);
                if (origLen == 0 && (long)origOff <= data.Length)
                {
                    int transDescOff = (int)transTableOffset + (i * 8);
                    uint transLen = ReadUInt32(data.Slice(transDescOff, 4), isBigEndian);
                    uint transOff = ReadUInt32(data.Slice(transDescOff + 4, 4), isBigEndian);
                    if ((long)transOff + transLen <= data.Length)
                    {
                        string headerText = Encoding.UTF8.GetString(data.Slice((int)transOff, (int)transLen));
                        ParseGettextHeaderBlock(headerText, metadata, ref locale, ref textEncoding);
                        headerEntryIndex = i;
                    }
                    break;
                }
            }

            // Pass 2: decode all entries with strict bounds checks. Descriptors may legally point several
            // entries at overlapping bytes, so the decoded total is bounded proportionally to the input to keep
            // a small corrupt table from expanding into gigabytes of duplicated strings.
            long decodedBudget = Math.Max(1L << 20, 32L * data.Length);
            long decodedTotal = 0;
            for (int i = 0; i < (int)stringCount; i++)
            {
                if (i == headerEntryIndex)
                {
                    continue;
                }

                int origDescOff = (int)origTableOffset + (i * 8);
                int transDescOff = (int)transTableOffset + (i * 8);
                uint origLen = ReadUInt32(data.Slice(origDescOff, 4), isBigEndian);
                uint origOff = ReadUInt32(data.Slice(origDescOff + 4, 4), isBigEndian);
                uint transLen = ReadUInt32(data.Slice(transDescOff, 4), isBigEndian);
                uint transOff = ReadUInt32(data.Slice(transDescOff + 4, 4), isBigEndian);

                if ((long)origOff + origLen > data.Length || (long)transOff + transLen > data.Length)
                {
                    error = $"Gettext .mo entry #{i} extends past end of file.";
                    return false;
                }

                decodedTotal += (long)origLen + transLen;
                if (decodedTotal > decodedBudget)
                {
                    error = $"Gettext .mo entries reference more than {decodedBudget} bytes of string data in a {data.Length}-byte file (overlapping descriptors).";
                    return false;
                }

                string rawKey = textEncoding.GetString(data.Slice((int)origOff, (int)origLen));
                string rawVal = textEncoding.GetString(data.Slice((int)transOff, (int)transLen));

                // Gettext .mo separates msgctxt and msgid with ASCII EOT (0x04).
                string? msgContext = null;
                string key = rawKey;
                int eotIdx = rawKey.IndexOf('\u0004');
                if (eotIdx >= 0)
                {
                    msgContext = rawKey.Substring(0, eotIdx);
                    key = rawKey.Substring(eotIdx + 1);
                }

                // Plural forms in .mo are NUL-separated; keep the first singular/primary form if NUL present.
                int nulKey = key.IndexOf('\0');
                if (nulKey >= 0)
                {
                    key = key.Substring(0, nulKey);
                }

                int nulVal = rawVal.IndexOf('\0');
                string val = nulVal >= 0 ? rawVal.Substring(0, nulVal) : rawVal;

                entries.Add(new LocalizationEntry
                {
                    Key = key,
                    Locale = locale ?? string.Empty,
                    Value = val,
                    Context = msgContext
                });
            }

            summary = new LocalizationTableSummary
            {
                FormatName = "GNU Gettext MO",
                Locale = locale,
                EntryCount = entries.Count,
                Entries = entries,
                Columns = new[] { "key", "locale", "value", "context" },
                Metadata = metadata,
                Diagnostics = diagnostics
            };
            return true;
        }

        public static bool TryParseGettextPo(
            ReadOnlySpan<byte> data,
            ExternalResourceLimits? limits,
            string? contextName,
            out LocalizationTableSummary? summary,
            out string? error)
        {
            summary = null;
            error = null;
            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(data.Length, contextName);

            if (!BinarySafetyClassifier.IsSafeUtf8Text(data, out string? safetyError))
            {
                error = $"Not a valid UTF-8 Gettext .po catalog: {safetyError}";
                return false;
            }

            string text = BinarySafetyClassifier.DecodeStrictUtf8(data);
            var entries = new List<LocalizationEntry>();
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? locale = null;
            Encoding unusedEncoding = Encoding.UTF8;

            string? currentContext = null;
            StringBuilder? currentId = null;
            StringBuilder? currentStr = null;
            int activeField = 0; // 1 = msgctxt, 2 = msgid, 3 = msgstr
            bool sawDirective = false;

            void FlushCurrent()
            {
                if (currentId == null)
                {
                    return;
                }

                string id = currentId.ToString();
                string val = currentStr?.ToString() ?? string.Empty;
                if (id.Length == 0 && entries.Count == 0 && !string.IsNullOrEmpty(val))
                {
                    ParseGettextHeaderBlock(val, metadata, ref locale, ref unusedEncoding);
                }
                else if (id.Length > 0)
                {
                    limits.EnsureWithinEntryLimit(entries.Count + 1, contextName);
                    entries.Add(new LocalizationEntry
                    {
                        Key = id,
                        Locale = locale ?? string.Empty,
                        Value = val,
                        Context = currentContext
                    });
                }

                currentContext = null;
                currentId = null;
                currentStr = null;
                activeField = 0;
            }

            using var reader = new StringReader(text);
            string? rawLine;
            while ((rawLine = reader.ReadLine()) != null)
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                {
                    FlushCurrent();
                    continue;
                }

                if (line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith("msgctxt ", StringComparison.Ordinal))
                {
                    if (currentId != null)
                    {
                        FlushCurrent();
                    }
                    sawDirective = true;
                    activeField = 1;
                    currentContext = TryUnquotePoString(line.Substring(8), out string? unquoted) ? unquoted : string.Empty;
                }
                else if (line.StartsWith("msgid ", StringComparison.Ordinal))
                {
                    if (currentId != null)
                    {
                        FlushCurrent();
                    }
                    sawDirective = true;
                    activeField = 2;
                    currentId = new StringBuilder();
                    if (TryUnquotePoString(line.Substring(6), out string? unquoted))
                    {
                        currentId.Append(unquoted);
                    }
                }
                else if (line.StartsWith("msgstr ", StringComparison.Ordinal))
                {
                    sawDirective = true;
                    activeField = 3;
                    currentStr = new StringBuilder();
                    if (TryUnquotePoString(line.Substring(7), out string? unquoted))
                    {
                        currentStr.Append(unquoted);
                    }
                }
                else if (line.StartsWith("msgstr[0] ", StringComparison.Ordinal))
                {
                    sawDirective = true;
                    activeField = 3;
                    currentStr = new StringBuilder();
                    if (TryUnquotePoString(line.Substring(10), out string? unquoted))
                    {
                        currentStr.Append(unquoted);
                    }
                }
                else if (line.StartsWith("msgid_plural ", StringComparison.Ordinal) || line.StartsWith("msgstr[", StringComparison.Ordinal))
                {
                    activeField = 0;
                }
                else if (line.StartsWith('"') && TryUnquotePoString(line, out string? continuation))
                {
                    if (activeField == 1)
                    {
                        currentContext = (currentContext ?? string.Empty) + continuation;
                    }
                    else if (activeField == 2 && currentId != null)
                    {
                        currentId.Append(continuation);
                    }
                    else if (activeField == 3 && currentStr != null)
                    {
                        currentStr.Append(continuation);
                    }
                }
            }

            FlushCurrent();

            if (!sawDirective)
            {
                error = "No Gettext msgid/msgstr directives were found.";
                return false;
            }

            // Backfill locale on entries if header appeared or locale was detected.
            if (!string.IsNullOrEmpty(locale))
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    if (string.IsNullOrEmpty(entries[i].Locale))
                    {
                        entries[i] = new LocalizationEntry
                        {
                            Key = entries[i].Key,
                            Locale = locale,
                            Value = entries[i].Value,
                            Context = entries[i].Context
                        };
                    }
                }
            }

            summary = new LocalizationTableSummary
            {
                FormatName = "Gettext PO",
                Locale = locale,
                EntryCount = entries.Count,
                Entries = entries,
                Columns = new[] { "key", "locale", "value", "context" },
                Metadata = metadata
            };
            return true;
        }

        public static bool TryParseDelimitedTable(
            ReadOnlySpan<byte> data,
            char delimiter,
            ExternalResourceLimits? limits,
            string? contextName,
            out LocalizationTableSummary? summary,
            out string? error)
        {
            summary = null;
            error = null;
            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(data.Length, contextName);

            if (data.IsEmpty)
            {
                error = "Delimited localization table is empty.";
                return false;
            }

            if (!BinarySafetyClassifier.IsSafeUtf8Text(data, out string? safetyError))
            {
                error = $"Refused to parse binary data as delimited text: {safetyError}";
                return false;
            }

            string text = BinarySafetyClassifier.DecodeStrictUtf8(data);
            if (!TryReadDelimitedRows(text, delimiter, limits, contextName, out var rows, out error))
            {
                return false;
            }

            if (rows.Count < 2)
            {
                error = "Delimited table must include a header row and at least one data row.";
                return false;
            }

            var header = rows[0];
            if (header.Count < 2)
            {
                error = "Delimited localization table must contain at least 2 columns.";
                return false;
            }

            for (int c = 0; c < header.Count; c++)
            {
                header[c] = header[c].Trim();
                if (string.IsNullOrWhiteSpace(header[c]))
                {
                    error = $"Delimited header column #{c} is empty.";
                    return false;
                }
            }

            // Enforce consistent column counts across all non-empty rows to prevent false positives.
            for (int r = 1; r < rows.Count; r++)
            {
                if (rows[r].Count != header.Count)
                {
                    error = $"Inconsistent column count at row {r + 1}: expected {header.Count}, found {rows[r].Count}.";
                    return false;
                }
            }

            int keyCol = FindColumnIndex(header, "key", "id", "msgid", "string_id", "term");
            if (keyCol < 0)
            {
                keyCol = 0;
            }

            int contextCol = FindColumnIndex(header, "context", "msgctxt", "comment", "notes", "description");
            int localeCol = FindColumnIndex(header, "locale", "lang", "language");
            int valueCol = FindColumnIndex(header, "value", "text", "translation", "msgstr");

            var entries = new List<LocalizationEntry>();
            string? singleLocale = null;

            if (localeCol >= 0 && valueCol >= 0 && localeCol != keyCol && valueCol != keyCol)
            {
                for (int r = 1; r < rows.Count; r++)
                {
                    var row = rows[r];
                    string key = row[keyCol];
                    if (string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    limits.EnsureWithinEntryLimit(entries.Count + 1, contextName);
                    entries.Add(new LocalizationEntry
                    {
                        Key = key,
                        Locale = row[localeCol].Trim(),
                        Value = row[valueCol],
                        Context = contextCol >= 0 ? NullIfEmpty(row[contextCol]) : null
                    });
                }
            }
            else if (valueCol >= 0 && valueCol != keyCol && header.Count <= (contextCol >= 0 ? 3 : 2))
            {
                for (int r = 1; r < rows.Count; r++)
                {
                    var row = rows[r];
                    string key = row[keyCol];
                    if (string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    limits.EnsureWithinEntryLimit(entries.Count + 1, contextName);
                    entries.Add(new LocalizationEntry
                    {
                        Key = key,
                        Locale = string.Empty,
                        Value = row[valueCol],
                        Context = contextCol >= 0 ? NullIfEmpty(row[contextCol]) : null
                    });
                }
            }
            else
            {
                var localeColumns = new List<int>();
                for (int c = 0; c < header.Count; c++)
                {
                    if (c == keyCol || c == contextCol)
                    {
                        continue;
                    }
                    localeColumns.Add(c);
                }

                if (localeColumns.Count == 1)
                {
                    singleLocale = header[localeColumns[0]];
                }

                for (int r = 1; r < rows.Count; r++)
                {
                    var row = rows[r];
                    string key = row[keyCol];
                    if (string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    string? ctx = contextCol >= 0 ? NullIfEmpty(row[contextCol]) : null;
                    foreach (int c in localeColumns)
                    {
                        limits.EnsureWithinEntryLimit(entries.Count + 1, contextName);
                        entries.Add(new LocalizationEntry
                        {
                            Key = key,
                            Locale = header[c],
                            Value = row[c],
                            Context = ctx
                        });
                    }
                }
            }

            if (entries.Count == 0)
            {
                error = "Delimited table contained no valid localization entries.";
                return false;
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["delimiter"] = delimiter == '\t' ? "tab" : "comma",
                ["rowCount"] = (rows.Count - 1).ToString(CultureInfo.InvariantCulture),
                ["columnCount"] = header.Count.ToString(CultureInfo.InvariantCulture)
            };

            summary = new LocalizationTableSummary
            {
                FormatName = delimiter == '\t' ? "TSV Localization Table" : "CSV Localization Table",
                Locale = singleLocale,
                EntryCount = entries.Count,
                Entries = entries,
                Columns = header.ToArray(),
                Metadata = metadata
            };
            return true;
        }

        public static bool TryParseJsonOrArb(
            ReadOnlySpan<byte> data,
            bool isArb,
            ExternalResourceLimits? limits,
            string? contextName,
            out LocalizationTableSummary? summary,
            out string? error)
        {
            summary = null;
            error = null;
            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(data.Length, contextName);

            if (data.IsEmpty)
            {
                error = "JSON/ARB localization file is empty.";
                return false;
            }

            if (!BinarySafetyClassifier.IsSafeUtf8Text(data, out string? safetyError))
            {
                error = $"Refused to parse binary data as JSON/ARB: {safetyError}";
                return false;
            }

            string text = BinarySafetyClassifier.DecodeStrictUtf8(data);
            int maxDepth = limits.MaxNestingDepth > 0 ? Math.Min(limits.MaxNestingDepth, 64) : 16;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    MaxDepth = maxDepth,
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            }
            catch (JsonException ex)
            {
                error = $"Invalid JSON syntax: {ex.Message}";
                return false;
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "Localization JSON/ARB root must be a JSON object.";
                    return false;
                }

                var root = doc.RootElement;

                // Reject 2D middleware schemas so they are never misclassified as localization JSON.
                if (root.TryGetProperty("skeleton", out _)
                    || root.TryGetProperty("FileReferences", out _)
                    || root.TryGetProperty("armature", out _)
                    || root.TryGetProperty("SubTexture", out _))
                {
                    error = "JSON object matches a 2D asset schema rather than a localization catalog.";
                    return false;
                }

                string? locale = TryInferLocaleFromFileName(contextName);
                var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var contextByKey = new Dictionary<string, string>(StringComparer.Ordinal);
                var entries = new List<LocalizationEntry>();

                if (root.TryGetProperty("@@locale", out var arbLocale) && arbLocale.ValueKind == JsonValueKind.String)
                {
                    locale = arbLocale.GetString();
                    if (!string.IsNullOrWhiteSpace(locale))
                    {
                        metadata["@@locale"] = locale;
                    }
                    isArb = true;
                }

                if (root.TryGetProperty("@@context", out var arbContext) && arbContext.ValueKind == JsonValueKind.String)
                {
                    string? ctx = arbContext.GetString();
                    if (!string.IsNullOrWhiteSpace(ctx))
                    {
                        metadata["@@context"] = ctx;
                    }
                    isArb = true;
                }

                // Collect @key metadata descriptions in ARB files.
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name.StartsWith("@@", StringComparison.Ordinal))
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            metadata[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        }
                        continue;
                    }

                    if (prop.Name.StartsWith('@') && prop.Name.Length > 1 && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        string targetKey = prop.Name.Substring(1);
                        if (prop.Value.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
                        {
                            string? desc = descProp.GetString();
                            if (!string.IsNullOrWhiteSpace(desc))
                            {
                                contextByKey[targetKey] = desc;
                            }
                        }
                    }
                }

                // Extract flat string values or 1-level nested locale -> { key -> string } maps.
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name.StartsWith('@'))
                    {
                        continue;
                    }

                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        limits.EnsureWithinEntryLimit(entries.Count + 1, contextName);
                        contextByKey.TryGetValue(prop.Name, out string? ctx);
                        entries.Add(new LocalizationEntry
                        {
                            Key = prop.Name,
                            Locale = locale ?? string.Empty,
                            Value = prop.Value.GetString() ?? string.Empty,
                            Context = ctx
                        });
                    }
                    else if (!isArb && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        // Allow 1-level nested locale maps where every child value is a string.
                        bool allStrings = true;
                        int childCount = 0;
                        foreach (var nested in prop.Value.EnumerateObject())
                        {
                            childCount++;
                            if (nested.Value.ValueKind != JsonValueKind.String)
                            {
                                allStrings = false;
                                break;
                            }
                        }

                        if (!allStrings || childCount == 0)
                        {
                            error = $"Property '{prop.Name}' is not a valid string localization mapping.";
                            return false;
                        }

                        foreach (var nested in prop.Value.EnumerateObject())
                        {
                            limits.EnsureWithinEntryLimit(entries.Count + 1, contextName);
                            entries.Add(new LocalizationEntry
                            {
                                Key = nested.Name,
                                Locale = prop.Name,
                                Value = nested.Value.GetString() ?? string.Empty
                            });
                        }
                    }
                    else
                    {
                        error = $"Unsupported JSON value kind '{prop.Value.ValueKind}' for localization key '{prop.Name}'.";
                        return false;
                    }
                }

                if (entries.Count == 0)
                {
                    error = "JSON/ARB object contained no localization string entries.";
                    return false;
                }

                summary = new LocalizationTableSummary
                {
                    FormatName = isArb ? "ARB Localization Catalog" : "JSON Localization Table",
                    Locale = locale,
                    EntryCount = entries.Count,
                    Entries = entries,
                    Columns = new[] { "key", "locale", "value", "context" },
                    Metadata = metadata
                };
                return true;
            }
        }

        public static string ExportToJson(LocalizationTableSummary summary)
        {
            ArgumentNullException.ThrowIfNull(summary);
            return JsonSerializer.Serialize(summary, DeterministicJsonOptions)
                .Replace("\r\n", "\n")
                .Replace("\r", "\n");
        }

        private static uint ReadUInt32(ReadOnlySpan<byte> bytes, bool isBigEndian)
        {
            return isBigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }

        private static void ParseGettextHeaderBlock(
            string headerText,
            Dictionary<string, string> metadata,
            ref string? locale,
            ref Encoding encoding)
        {
            using var reader = new StringReader(headerText);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                if (key.Length == 0)
                {
                    continue;
                }

                metadata[key] = value;

                if (key.Equals("Language", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                {
                    locale = value;
                }
                else if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = value.IndexOf("charset=", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        string charset = value.Substring(idx + 8).Trim().Trim(';');
                        if (charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                            || charset.Equals("utf8", StringComparison.OrdinalIgnoreCase))
                        {
                            encoding = Encoding.UTF8;
                        }
                        else if (charset.Equals("iso-8859-1", StringComparison.OrdinalIgnoreCase)
                            || charset.Equals("latin1", StringComparison.OrdinalIgnoreCase))
                        {
                            encoding = Encoding.Latin1;
                        }
                    }
                }
            }
        }

        private static bool TryUnquotePoString(string raw, out string? result)
        {
            result = null;
            string trimmed = raw.Trim();
            if (trimmed.Length < 2 || trimmed[0] != '"' || trimmed[trimmed.Length - 1] != '"')
            {
                return false;
            }

            var sb = new StringBuilder(trimmed.Length - 2);
            for (int i = 1; i < trimmed.Length - 1; i++)
            {
                char ch = trimmed[i];
                if (ch == '\\' && i + 1 < trimmed.Length - 1)
                {
                    i++;
                    char next = trimmed[i];
                    sb.Append(next switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '"' => '"',
                        '\\' => '\\',
                        _ => next
                    });
                }
                else
                {
                    sb.Append(ch);
                }
            }

            result = sb.ToString();
            return true;
        }

        private static bool TryReadDelimitedRows(
            string text,
            char delimiter,
            ExternalResourceLimits limits,
            string? contextName,
            out List<List<string>> rows,
            out string? error)
        {
            rows = new List<List<string>>();
            error = null;

            var currentRow = new List<string>();
            var field = new StringBuilder();
            bool inQuotes = false;
            bool fieldStarted = false;

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        field.Append(ch);
                    }
                }
                else
                {
                    if (ch == '"' && !fieldStarted)
                    {
                        inQuotes = true;
                        fieldStarted = true;
                    }
                    else if (ch == delimiter)
                    {
                        currentRow.Add(field.ToString());
                        field.Clear();
                        fieldStarted = false;
                    }
                    else if (ch == '\r' || ch == '\n')
                    {
                        if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        {
                            i++;
                        }

                        if (currentRow.Count > 0 || field.Length > 0 || fieldStarted)
                        {
                            currentRow.Add(field.ToString());
                            field.Clear();
                            fieldStarted = false;

                            if (!IsBlankRow(currentRow))
                            {
                                limits.EnsureWithinEntryLimit(rows.Count + 1, contextName);
                                rows.Add(currentRow);
                            }

                            currentRow = new List<string>();
                        }
                    }
                    else
                    {
                        field.Append(ch);
                        fieldStarted = true;
                    }
                }
            }

            if (inQuotes)
            {
                error = "Unterminated quoted field in delimited localization table.";
                return false;
            }

            if (currentRow.Count > 0 || field.Length > 0 || fieldStarted)
            {
                currentRow.Add(field.ToString());
                if (!IsBlankRow(currentRow))
                {
                    limits.EnsureWithinEntryLimit(rows.Count + 1, contextName);
                    rows.Add(currentRow);
                }
            }

            return true;
        }

        private static bool IsBlankRow(List<string> row)
        {
            for (int i = 0; i < row.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(row[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static int FindColumnIndex(List<string> header, params string[] candidates)
        {
            for (int i = 0; i < header.Count; i++)
            {
                for (int j = 0; j < candidates.Length; j++)
                {
                    if (header[i].Equals(candidates[j], StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }
            return -1;
        }

        private static string? NullIfEmpty(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static string? TryInferLocaleFromFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            string stem = Path.GetFileNameWithoutExtension(fileName);
            int underscore = stem.LastIndexOf('_');
            if (underscore > 0 && underscore + 1 < stem.Length)
            {
                string suffix = stem.Substring(underscore + 1);
                if (suffix.Length is >= 2 and <= 8)
                {
                    return suffix;
                }
            }

            return null;
        }
    }
}
