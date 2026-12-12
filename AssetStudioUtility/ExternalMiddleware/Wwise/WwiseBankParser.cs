#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public enum WwiseHircObjectType : byte
    {
        Settings = 1,
        Sound = 2,
        EventAction = 3,
        Event = 4,
        RandomSequenceContainer = 5,
        SwitchContainer = 6,
        ActorMixer = 7,
        AudioBus = 8,
        BlendContainer = 9,
        MusicSegment = 10,
        MusicTrack = 11,
        MusicSwitchContainer = 12,
        MusicPlaylistContainer = 13
    }

    public sealed class WwiseEmbeddedMediaEntry
    {
        public uint MediaId { get; init; }
        public int DataOffsetInContainer { get; init; }
        public int DataSize { get; init; }
        public WwiseWemInfo? WemInfo { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class WwiseHircSoundEntry
    {
        public uint ObjectId { get; init; }
        public uint PluginId { get; init; }
        public byte StreamType { get; init; }
        public uint SourceMediaId { get; init; }
        public uint InMemoryMediaSize { get; init; }
    }

    public sealed class WwiseHircActionEntry
    {
        public uint ObjectId { get; init; }
        public byte Scope { get; init; }
        public byte ActionType { get; init; }
        public uint ReferencedObjectId { get; init; }
    }

    public sealed class WwiseHircEventEntry
    {
        public uint ObjectId { get; init; }
        public IReadOnlyList<uint> ActionIds { get; init; } = Array.Empty<uint>();
        public IReadOnlyList<uint> LinkedMediaIds { get; init; } = Array.Empty<uint>();
    }

    public sealed class WwiseBankParseResult
    {
        public bool IsValid { get; init; }
        public uint BankVersion { get; init; }
        public uint BankId { get; init; }
        public uint LanguageId { get; init; }
        public uint ProjectId { get; init; }
        public IReadOnlyList<string> ChunkIds { get; init; } = Array.Empty<string>();
        public IReadOnlyList<WwiseEmbeddedMediaEntry> EmbeddedMedia { get; init; } = Array.Empty<WwiseEmbeddedMediaEntry>();
        public IReadOnlyList<WwiseHircSoundEntry> Sounds { get; init; } = Array.Empty<WwiseHircSoundEntry>();
        public IReadOnlyList<WwiseHircActionEntry> Actions { get; init; } = Array.Empty<WwiseHircActionEntry>();
        public IReadOnlyList<WwiseHircEventEntry> Events { get; init; } = Array.Empty<WwiseHircEventEntry>();
        public IReadOnlyDictionary<uint, string> BankNames { get; init; } = new Dictionary<uint, string>();
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public static class WwiseBankParser
    {
        public static bool HasBkhdSignature(ReadOnlySpan<byte> header)
        {
            return header.Length >= 4
                && header[0] == (byte)'B'
                && header[1] == (byte)'K'
                && header[2] == (byte)'H'
                && header[3] == (byte)'D';
        }

        public static WwiseBankParseResult Parse(
            ReadOnlySpan<byte> data,
            ExternalResourceLimits? limits = null)
        {
            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(data.Length, "Wwise BNK");

            var diagnostics = new List<string>();
            if (!HasBkhdSignature(data))
            {
                diagnostics.Add("Input does not start with a Wwise 'BKHD' header.");
                return new WwiseBankParseResult
                {
                    IsValid = false,
                    Diagnostics = diagnostics
                };
            }

            uint bankVersion = 0;
            uint bankId = 0;
            uint languageId = 0;
            uint projectId = 0;

            var chunkIds = new List<string>();
            var didxEntries = new List<(uint MediaId, uint Offset, uint Size)>();
            var sounds = new List<WwiseHircSoundEntry>();
            var actions = new List<WwiseHircActionEntry>();
            var rawEvents = new List<(uint ObjectId, uint[] ActionIds)>();
            var bankNames = new Dictionary<uint, string>();

            int dataChunkPayloadStart = -1;
            int dataChunkPayloadLength = 0;

            int pos = 0;
            int chunkCount = 0;
            while (pos + 8 <= data.Length)
            {
                chunkCount++;
                limits.EnsureWithinEntryLimit(chunkCount, "Wwise BNK chunks");

                string fourCc = Encoding.ASCII.GetString(data.Slice(pos, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
                int payloadStart = pos + 8;
                if (chunkSize > (uint)(data.Length - payloadStart))
                {
                    diagnostics.Add($"Truncated Wwise BNK chunk '{fourCc}' at offset {pos} (declared {chunkSize} bytes).");
                    break;
                }

                int payloadLen = (int)chunkSize;
                chunkIds.Add(fourCc);
                var payload = data.Slice(payloadStart, payloadLen);

                if (fourCc == "BKHD")
                {
                    if (payloadLen >= 4) bankVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                    if (payloadLen >= 8) bankId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                    if (payloadLen >= 12) languageId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
                    if (payloadLen >= 20) projectId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(16, 4));
                }
                else if (fourCc == "DIDX")
                {
                    int entryCount = payloadLen / 12;
                    limits.EnsureWithinEntryLimit(entryCount, "Wwise DIDX entries");
                    for (int i = 0; i < entryCount; i++)
                    {
                        int off = i * 12;
                        uint mediaId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(off, 4));
                        uint mediaOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(off + 4, 4));
                        uint mediaSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(off + 8, 4));
                        didxEntries.Add((mediaId, mediaOffset, mediaSize));
                    }
                }
                else if (fourCc == "DATA")
                {
                    dataChunkPayloadStart = payloadStart;
                    dataChunkPayloadLength = payloadLen;
                }
                else if (fourCc == "HIRC")
                {
                    ParseHircChunk(payload, sounds, actions, rawEvents, diagnostics, limits);
                }
                else if (fourCc == "STID")
                {
                    ParseStidChunk(payload, bankNames, diagnostics, limits);
                }

                pos = payloadStart + payloadLen;
            }

            // Slice and inspect embedded WEMs from DATA using DIDX
            var embeddedMedia = new List<WwiseEmbeddedMediaEntry>(didxEntries.Count);
            if (didxEntries.Count > 0)
            {
                if (dataChunkPayloadStart < 0)
                {
                    diagnostics.Add("DIDX chunk is present without a companion DATA chunk.");
                }
                else
                {
                    for (int i = 0; i < didxEntries.Count; i++)
                    {
                        var entry = didxEntries[i];
                        if ((long)entry.Offset + entry.Size > dataChunkPayloadLength)
                        {
                            diagnostics.Add($"DIDX media {entry.MediaId} bounds ({entry.Offset}+{entry.Size}) exceed DATA chunk size ({dataChunkPayloadLength}).");
                            embeddedMedia.Add(new WwiseEmbeddedMediaEntry
                            {
                                MediaId = entry.MediaId,
                                DataOffsetInContainer = dataChunkPayloadStart + (int)Math.Min(entry.Offset, (uint)dataChunkPayloadLength),
                                DataSize = 0,
                                Diagnostic = "Embedded WEM bounds exceed DATA chunk."
                            });
                            continue;
                        }

                        int absOffset = dataChunkPayloadStart + (int)entry.Offset;
                        int size = (int)entry.Size;
                        var wemSpan = data.Slice(absOffset, size);
                        WwiseWemInfo wemInfo;
                        try
                        {
                            wemInfo = WwiseWemParser.Parse(wemSpan, limits);
                        }
                        catch (ExternalResourceLimitException ex)
                        {
                            // One implausible embedded WEM (e.g. corrupt duration) must not discard the whole bank.
                            diagnostics.Add($"DIDX media {entry.MediaId}: {ex.Message}");
                            wemInfo = new WwiseWemInfo { IsValid = false, Diagnostic = ex.Message };
                        }

                        embeddedMedia.Add(new WwiseEmbeddedMediaEntry
                        {
                            MediaId = entry.MediaId,
                            DataOffsetInContainer = absOffset,
                            DataSize = size,
                            WemInfo = wemInfo,
                            Diagnostic = wemInfo.Diagnostic
                        });
                    }
                }
            }

            // Resolve Event -> Action -> Sound SFX/Voice -> SourceMediaId links
            var soundById = new Dictionary<uint, WwiseHircSoundEntry>(sounds.Count);
            for (int i = 0; i < sounds.Count; i++)
            {
                soundById[sounds[i].ObjectId] = sounds[i];
            }

            var actionById = new Dictionary<uint, WwiseHircActionEntry>(actions.Count);
            for (int i = 0; i < actions.Count; i++)
            {
                actionById[actions[i].ObjectId] = actions[i];
            }

            var events = new List<WwiseHircEventEntry>(rawEvents.Count);
            for (int i = 0; i < rawEvents.Count; i++)
            {
                var (evtId, actionIds) = rawEvents[i];
                var linkedMedia = new List<uint>();
                for (int a = 0; a < actionIds.Length; a++)
                {
                    if (actionById.TryGetValue(actionIds[a], out var act)
                        && soundById.TryGetValue(act.ReferencedObjectId, out var snd)
                        && snd.SourceMediaId != 0
                        && !linkedMedia.Contains(snd.SourceMediaId))
                    {
                        linkedMedia.Add(snd.SourceMediaId);
                    }
                }

                events.Add(new WwiseHircEventEntry
                {
                    ObjectId = evtId,
                    ActionIds = actionIds,
                    LinkedMediaIds = linkedMedia
                });
            }

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["containerKind"] = "WwiseBNK",
                ["bankVersion"] = bankVersion.ToString(),
                ["bankId"] = bankId.ToString(),
                ["languageId"] = languageId.ToString(),
                ["embeddedMediaCount"] = embeddedMedia.Count.ToString(),
                ["hircSoundCount"] = sounds.Count.ToString(),
                ["hircActionCount"] = actions.Count.ToString(),
                ["hircEventCount"] = events.Count.ToString()
            };

            if (bankNames.TryGetValue(bankId, out var resolvedBankName) && !string.IsNullOrEmpty(resolvedBankName))
            {
                metadata["bankName"] = resolvedBankName;
            }

            return new WwiseBankParseResult
            {
                IsValid = true,
                BankVersion = bankVersion,
                BankId = bankId,
                LanguageId = languageId,
                ProjectId = projectId,
                ChunkIds = chunkIds,
                EmbeddedMedia = embeddedMedia,
                Sounds = sounds,
                Actions = actions,
                Events = events,
                BankNames = bankNames,
                Diagnostics = diagnostics,
                Metadata = metadata
            };
        }

        private static void ParseHircChunk(
            ReadOnlySpan<byte> payload,
            List<WwiseHircSoundEntry> sounds,
            List<WwiseHircActionEntry> actions,
            List<(uint ObjectId, uint[] ActionIds)> rawEvents,
            List<string> diagnostics,
            ExternalResourceLimits limits)
        {
            if (payload.Length < 4)
            {
                return;
            }

            uint numObjects = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
            limits.EnsureWithinEntryLimit(numObjects, "Wwise HIRC objects");

            int pos = 4;
            for (uint i = 0; i < numObjects; i++)
            {
                if (pos + 5 > payload.Length)
                {
                    diagnostics.Add($"Truncated HIRC object header at index {i}.");
                    break;
                }

                byte objectType = payload[pos];
                uint sectionSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos + 1, 4));
                int sectionStart = pos + 5;
                if (sectionSize > (uint)(payload.Length - sectionStart))
                {
                    diagnostics.Add($"Truncated HIRC object body at index {i} (declared {sectionSize} bytes).");
                    break;
                }

                int sectionLen = (int)sectionSize;
                if (sectionLen >= 4)
                {
                    var body = payload.Slice(sectionStart, sectionLen);
                    uint objectId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(0, 4));

                    if (objectType == (byte)WwiseHircObjectType.Sound && sectionLen >= 13)
                    {
                        uint pluginId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(4, 4));
                        byte streamType = body[8];
                        uint sourceMediaId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(9, 4));
                        uint inMemorySize = sectionLen >= 17
                            ? BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(13, 4))
                            : 0u;

                        sounds.Add(new WwiseHircSoundEntry
                        {
                            ObjectId = objectId,
                            PluginId = pluginId,
                            StreamType = streamType,
                            SourceMediaId = sourceMediaId,
                            InMemoryMediaSize = inMemorySize
                        });
                    }
                    else if (objectType == (byte)WwiseHircObjectType.EventAction && sectionLen >= 10)
                    {
                        byte scope = body[4];
                        byte actionType = body[5];
                        uint referencedObjectId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(6, 4));

                        actions.Add(new WwiseHircActionEntry
                        {
                            ObjectId = objectId,
                            Scope = scope,
                            ActionType = actionType,
                            ReferencedObjectId = referencedObjectId
                        });
                    }
                    else if (objectType == (byte)WwiseHircObjectType.Event && sectionLen >= 5)
                    {
                        uint[] actionIds = ParseEventActionIds(body, limits);
                        rawEvents.Add((objectId, actionIds));
                    }
                }

                pos = sectionStart + sectionLen;
            }
        }

        private static uint[] ParseEventActionIds(ReadOnlySpan<byte> body, ExternalResourceLimits limits)
        {
            // Wwise >= 122 encodes actionCount as 1 byte; older versions encode it as 4 bytes.
            int bodyLen = body.Length;
            int byteCount = body[4];
            if (bodyLen == 5 + byteCount * 4)
            {
                limits.EnsureWithinEntryLimit(byteCount, "Wwise Event actions");
                var ids = new uint[byteCount];
                for (int i = 0; i < byteCount; i++)
                {
                    ids[i] = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(5 + i * 4, 4));
                }
                return ids;
            }

            if (bodyLen >= 8)
            {
                uint uintCount = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(4, 4));
                if (uintCount <= (uint)((bodyLen - 8) / 4))
                {
                    limits.EnsureWithinEntryLimit(uintCount, "Wwise Event actions");
                    var ids = new uint[uintCount];
                    for (int i = 0; i < ids.Length; i++)
                    {
                        ids[i] = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(8 + i * 4, 4));
                    }
                    return ids;
                }
            }

            return Array.Empty<uint>();
        }

        private static void ParseStidChunk(
            ReadOnlySpan<byte> payload,
            Dictionary<uint, string> bankNames,
            List<string> diagnostics,
            ExternalResourceLimits limits)
        {
            if (payload.Length < 8)
            {
                return;
            }

            uint numEntries = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
            limits.EnsureWithinEntryLimit(numEntries, "Wwise STID entries");

            int pos = 8;
            for (uint i = 0; i < numEntries; i++)
            {
                if (pos + 5 > payload.Length)
                {
                    diagnostics.Add($"Truncated STID entry at index {i}.");
                    break;
                }

                uint entryBankId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos, 4));
                byte nameLen = payload[pos + 4];
                pos += 5;
                if (pos + nameLen > payload.Length)
                {
                    diagnostics.Add($"Truncated STID string at index {i}.");
                    break;
                }

                string name = Encoding.UTF8.GetString(payload.Slice(pos, nameLen));
                pos += nameLen;
                bankNames[entryBankId] = name;
            }
        }
    }
}
