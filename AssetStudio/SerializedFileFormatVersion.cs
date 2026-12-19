using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AssetStudio
{
    public enum SerializedFileFormatVersion
    {
        Unsupported = 1,
        Unknown_2 = 2,
        Unknown_3 = 3,
        /// <summary>
        /// 1.2.0 to 2.0.0
        /// </summary>
        Unknown_5 = 5,
        /// <summary>
        /// 2.1.0 to 2.6.1
        /// </summary>
        Unknown_6 = 6,
        /// <summary>
        /// 3.0.0b
        /// </summary>
        Unknown_7 = 7,
        /// <summary>
        /// 3.0.0 to 3.4.2
        /// </summary>
        Unknown_8 = 8,
        /// <summary>
        /// 3.5.0 to 4.7.2
        /// </summary>
        Unknown_9 = 9,
        /// <summary>
        /// 5.0.0aunk1
        /// </summary>
        Unknown_10 = 10,
        /// <summary>
        /// 5.0.0aunk2
        /// </summary>
        HasScriptTypeIndex = 11,
        /// <summary>
        /// 5.0.0aunk3
        /// </summary>
        Unknown_12 = 12,
        /// <summary>
        /// 5.0.0aunk4
        /// </summary>
        HasTypeTreeHashes = 13,
        /// <summary>
        /// 5.0.0unk
        /// </summary>
        Unknown_14 = 14,
        /// <summary>
        /// 5.0.1 to 5.4.0
        /// </summary>
        SupportsStrippedObject = 15,
        /// <summary>
        /// 5.5.0a
        /// </summary>
        RefactoredClassId = 16,
        /// <summary>
        /// 5.5.0unk to 2018.4
        /// </summary>
        RefactorTypeData = 17,
        /// <summary>
        /// 2019.1a
        /// </summary>
        RefactorShareableTypeTreeData = 18,
        /// <summary>
        /// 2019.1unk
        /// </summary>
        TypeTreeNodeWithTypeFlags = 19,
        /// <summary>
        /// 2019.2
        /// </summary>
        SupportsRefObject = 20,
        /// <summary>
        /// 2019.3 to 2019.4
        /// </summary>
        StoresTypeDependencies = 21,
        /// <summary>
        /// 2020.1 to 6000.4
        /// </summary>
        LargeFilesSupport = 22,
        /// <summary>
        /// 6000.5 and up: each type also stores the content hash of its TypeTree, and the TypeTree is a
        /// self-describing "tthm" block that the build can move out of the file (ContentBuildFlags.ExtractTypeTree).
        /// Formats 24, 25, and 27 are unrecognized transitional versions and are rejected with a version-incompatible diagnostic.
        /// </summary>
        ExtractableTypeTree = 23,
        /// <summary>
        /// Unity 6000.7 stores shared TypeTree subtrees in a file-local table (format 26, tthm data version 33)
        /// with 8-byte shader/compute resource bindings.
        /// </summary>
        SharedTypeTreesFormat26 = 26,
        /// <summary>
        /// Unity 7000.0.0a22 stores shared subtrees in a file-local table (format 28, tthm data version 35).
        /// Versions above 28 are rejected as unsupported future formats.
        /// </summary>
        SharedTypeTrees = 28
    }
}
