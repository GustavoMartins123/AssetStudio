using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// Format tokens used by dictionary mutations. The same tokens are exported as libFuzzer/AFL ".dict" files under
    /// Corpus/dictionaries so external coverage-guided fuzzers share them.
    /// </summary>
    public static class Dictionaries
    {
        public static readonly IReadOnlyList<byte[]> Containers = Tokens(
            "UnityFS\0", "UnityWeb\0", "UnityRaw\0", "UnityArchive\0", "TuanjieWeb\0", "UnityWebData1.0\0", "5.x.x\0",
            "2022.3.20f1\0", "6000.5.0f1\0", "CAB-", ".resS", ".resource", "archive:/", "PK\u0003\u0004", "PK\u0005\u0006",
            "manifest.json", "payload/", "../", "..\\", "\u001f\u008b", "brotli", "UnityWeb Compressed Content (brotli)",
            "]\u0000\u0000\u0001\u0000", "\u0028\u00b5\u002f\u00fd", "m_InternalIds", "m_KeyDataString", "m_BucketDataString",
            "m_EntryDataString", "m_ProviderIds", "m_InternalIdPrefixes", "{UnityEngine.AddressableAssets.Addressables.RuntimePath}");

        public static readonly IReadOnlyList<byte[]> SerializedFile = Tokens(
            "2022.3.20f1\0", "2019.4.40f1\0", "5.6.7f1\0", "6000.5.0f1\0", "7000.0.0a22\0", "2022.3.62t19\0",
            "library/unity default resources\0", "Resources/unity_builtin_extra\0", "archive:/CAB-0/CAB-0\0", "tthm",
            "mhtt", "Base\0", "m_Name\0", "string\0", "Array\0", "int\0", "data\0", "size\0");

        public static readonly IReadOnlyList<byte[]> TypeTrees = Tokens(
            "TPK*", "{\"SchemaVersion\":1,", "\"Classes\":[", "\"Nodes\":[", "\"Level\":", "\"Type\":", "\"Name\":", "\"ByteSize\":",
            "\"MetaFlag\":16384", "\"ClassId\":114", "\"UnityVersion\":\"2022.3.20f1\"", "ManagedReferencesRegistry\0", "ReferencedObject\0",
            "ReferencedObjectData\0", "TypelessData\0", "vector\0", "map\0", "pair\0", "Array\0", "PPtr<", "SInt64\0", "m_PathID\0",
            "m_FileID\0", "string\0", "staticvector\0", "tthm");

        public static readonly IReadOnlyList<byte[]> Assets = Tokens(
            "ASF1", "FSB5", "SMOL", "RIFF", "WAVE", "fmt ", "data", "OggS", "vorbis", "\u00af\u001b\u00b1\u00fa", "\u0003\u0002\u0023\u0007",
            "DXBC", "SHDR", "SHEX", "ftyp", "moov", "\u001aE\u00df\u00a3", "@UTF", "AFS2", "BKHD", "DIDX");

        public static readonly IReadOnlyList<byte[]> ComputeShader = Tokens(
            "CSMain", "main", "DXBC", "DXIL", "SHDR", "SHEX", "GWCS", "SMOL", "\u0003\u0002\u0023\u0007",
            "@compute", "@workgroup_size", "group(", "binding(", "RWStructuredBuffer", "StructuredBuffer",
            "RWTexture2D", "cbuffer", "#version 450", "layout(local_size_x", "kernel void", "device ",
            "6000.5.0f1", "6000.7.0a1", "7000.0.0a1", "2022.3.20f1", "m_Variants", "m_Kernels", "m_Resources",
            "m_ConstantBuffers", "m_AssetGuid", "m_Platform", "m_Code");

        public static readonly IReadOnlyList<byte[]> DxilSm6 = Tokens(
            "DXBC", "DXIL", "ISGN", "OSGN", "PSV0", "RDEF", "STAT", "SFI0", "BC\u00c0\u00de",
            "dx.op.", "dx.entryPoints", "dx.resources", "dx.shaderModel", "dx.version",
            "dx.op.createHandle", "dx.op.createHandleFromHeap", "dx.op.createHandleFromBinding",
            "dx.op.annotateHandle", "dx.op.bufferLoad", "dx.op.bufferStore", "dx.op.rawBufferLoad",
            "dx.op.rawBufferStore", "dx.op.atomicBinOp", "dx.op.atomicCompareExchange",
            "dx.op.textureLoad", "dx.op.textureStore", "dx.op.sample", "dx.op.loadInput",
            "dx.op.storeOutput", "dx.op.threadId", "dx.op.groupId", "dx.op.barrier",
            "dx.op.waveReadLaneAt", "dx.op.waveActiveBallot", "cbufferLoadLegacy", "CSMain", "VSMain", "PSMain");

        public static readonly IReadOnlyList<byte[]> ExternalMiddleware = Tokens(
            "HCA\0", "fmt\0", "comp", "dec\0", "vbr\0", "ath\0", "loop", "ciph", "rva\0", "comm", "pad\0",
            "CPK ", "@UTF", "TOC ", "ITOC", "GTOC", "ETOC", "HTOC", "CRILAYLA", "AFS2",
            "FSB5", "RIFF", "WAVE", "fmt ", "data", "seek", "JUNK", "XMA2", "OpusHead", "OggS",
            "BKHD", "DIDX", "DATA", "HIRC", "STID",
            "CRID", "@SFV", "@SFA", "@SBT", "@CUE", "@ALP", "H264", "VP90", "MPEG", "HCA ");

        public static readonly IReadOnlyList<byte[]> ArchiveSecurity = Tokens(
            "../", "..\\", "/../", "\\..\\", "C:\\", "C:", "\\\\server\\share\\", "\\\\?\\", "\\\\.\\",
            "//server/share/", "\0", "\r\n", "CON", "PRN", "AUX", "NUL", "COM1", "LPT1", "LPT\u00b9",
            "PK\u0003\u0004", "PK\u0001\u0002", "PK\u0005\u0006", "manifest.json", "payload/",
            "\"schemaVersion\":1", "\"entries\":[", "\"targetPath\":", "\"packagePath\":", "\"sha256\":",
            "\"byteLength\":", "assets/", "res/", "lib/", "AndroidManifest.xml", "classes.dex");

        private static IReadOnlyList<byte[]> Tokens(params string[] tokens) =>
            tokens.Select(t => t.Select(c => (byte)c).ToArray()).ToArray();

        public static IReadOnlyList<byte[]> ForTarget(string target) => target switch
        {
            "containers" => Containers,
            "serialized-file" => SerializedFile,
            "typetrees" => TypeTrees,
            "assets" => Assets,
            "compute-shader" => ComputeShader,
            "dxil-sm6" => DxilSm6,
            "external-middleware" => ExternalMiddleware,
            "archive-security" => ArchiveSecurity,
            _ => Containers
        };

        /// <summary>Writes a libFuzzer/AFL compatible dictionary file (kw_N="\xNN...").</summary>
        public static void WriteDictionaryFile(string path, IReadOnlyList<byte[]> tokens)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# AssetStudio fuzzing dictionary (libFuzzer / AFL format). Generated by --generate-corpus.");
            for (int i = 0; i < tokens.Count; i++)
            {
                sb.Append("kw_").Append(i).Append("=\"");
                foreach (byte b in tokens[i])
                {
                    if (b >= 0x20 && b < 0x7F && b != (byte)'"' && b != (byte)'\\')
                    {
                        sb.Append((char)b);
                    }
                    else
                    {
                        sb.Append("\\x").Append(b.ToString("X2"));
                    }
                }
                sb.AppendLine("\"");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, sb.ToString());
        }
    }
}
