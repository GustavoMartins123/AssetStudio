#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AssetStudio.SceneExport.Recovery;

/// <summary>
/// Describes a single serialized field for a generated Unity MonoBehaviour C# stub.
/// </summary>
public sealed record MonoBehaviourStubFieldDescriptor(
    string Name,
    string UnityTypeName,
    bool IsCollection = false,
    bool UseListCollection = false,
    string? ElementUnityTypeName = null,
    bool IsPublic = true);

/// <summary>
/// Describes a nested [System.Serializable] class or struct referenced by a MonoBehaviour stub.
/// </summary>
public sealed record MonoBehaviourStubNestedTypeDescriptor(
    string TypeName,
    IReadOnlyList<MonoBehaviourStubFieldDescriptor> Fields);

/// <summary>
/// Input schema used to generate a compilable C# structural stub and Unity .cs.meta file.
/// </summary>
public sealed record MonoBehaviourStubSchema(
    string ClassName,
    string? NamespaceName,
    string? AssemblyName,
    IReadOnlyList<MonoBehaviourStubFieldDescriptor> Fields,
    IReadOnlyList<MonoBehaviourStubNestedTypeDescriptor>? NestedTypes = null,
    string BaseClassName = "UnityEngine.MonoBehaviour");

/// <summary>
/// Preview and generation output for a single compilable MonoBehaviour C# stub.
/// </summary>
public sealed record MonoBehaviourStubResult(
    string ClassName,
    string NamespaceName,
    string AssemblyName,
    string FileName,
    string RelativeAssetPath,
    string MetaRelativeAssetPath,
    string DeterministicGuid,
    string CSharpSource,
    string MetaFileContent,
    int FieldCount,
    int NestedTypeCount,
    int FallbackFieldCount,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Generates deterministic, compilable C# structural stubs and matching Unity .cs.meta files
/// from MonoScript metadata, TypeTrees, or dumped OrderedDictionary field maps.
/// </summary>
public static class MonoBehaviourStubGenerator
{
    private const string DefaultClassName = "RecoveredMonoBehaviour";
    private const string DefaultBaseClassName = "UnityEngine.MonoBehaviour";
    private const string DefaultAssemblyFolder = "Assembly-CSharp";

    private static readonly HashSet<string> UnityBaseMonoBehaviourFields = new(StringComparer.Ordinal)
    {
        "m_ObjectHideFlags",
        "m_CorrespondingSourceObject",
        "m_PrefabInstance",
        "m_PrefabAsset",
        "m_PrefabInternal",
        "m_PrefabParentObject",
        "m_GameObject",
        "m_Enabled",
        "m_EditorHideFlags",
        "m_Script",
        "m_Name",
        "m_EditorClassIdentifier"
    };

    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while"
    };

    private static readonly Dictionary<string, string> KnownUnityEngineObjectTypes = new(StringComparer.Ordinal)
    {
        ["Object"] = "UnityEngine.Object",
        ["GameObject"] = "UnityEngine.GameObject",
        ["Component"] = "UnityEngine.Component",
        ["Behaviour"] = "UnityEngine.Behaviour",
        ["MonoBehaviour"] = "UnityEngine.MonoBehaviour",
        ["ScriptableObject"] = "UnityEngine.ScriptableObject",
        ["Transform"] = "UnityEngine.Transform",
        ["RectTransform"] = "UnityEngine.RectTransform",
        ["Material"] = "UnityEngine.Material",
        ["Shader"] = "UnityEngine.Shader",
        ["Texture"] = "UnityEngine.Texture",
        ["Texture2D"] = "UnityEngine.Texture2D",
        ["Texture3D"] = "UnityEngine.Texture3D",
        ["Cubemap"] = "UnityEngine.Cubemap",
        ["RenderTexture"] = "UnityEngine.RenderTexture",
        ["Sprite"] = "UnityEngine.Sprite",
        ["Mesh"] = "UnityEngine.Mesh",
        ["AudioClip"] = "UnityEngine.AudioClip",
        ["AnimationClip"] = "UnityEngine.AnimationClip",
        ["RuntimeAnimatorController"] = "UnityEngine.RuntimeAnimatorController",
        ["Animator"] = "UnityEngine.Animator",
        ["Avatar"] = "UnityEngine.Avatar",
        ["Font"] = "UnityEngine.Font",
        ["TextAsset"] = "UnityEngine.TextAsset",
        ["Camera"] = "UnityEngine.Camera",
        ["Light"] = "UnityEngine.Light",
        ["Canvas"] = "UnityEngine.Canvas",
        ["CanvasRenderer"] = "UnityEngine.CanvasRenderer",
        ["Collider"] = "UnityEngine.Collider",
        ["Collider2D"] = "UnityEngine.Collider2D",
        ["Rigidbody"] = "UnityEngine.Rigidbody",
        ["Rigidbody2D"] = "UnityEngine.Rigidbody2D",
        ["MeshFilter"] = "UnityEngine.MeshFilter",
        ["MeshRenderer"] = "UnityEngine.MeshRenderer",
        ["SkinnedMeshRenderer"] = "UnityEngine.SkinnedMeshRenderer",
        ["SpriteRenderer"] = "UnityEngine.SpriteRenderer",
        ["AudioSource"] = "UnityEngine.AudioSource",
        ["ParticleSystem"] = "UnityEngine.ParticleSystem",
        ["TerrainData"] = "UnityEngine.TerrainData"
    };

    private static readonly HashSet<string> UnityIntrinsicValueTypes = new(StringComparer.Ordinal)
    {
        "Vector2f", "Vector2", "float2",
        "Vector3f", "Vector3", "float3",
        "Vector4f", "Vector4", "float4",
        "Vector2Int", "int2",
        "Vector3Int", "int3",
        "Quaternionf", "Quaternion",
        "ColorRGBA", "Color",
        "Color32",
        "Rectf", "Rect",
        "RectInt",
        "Bounds", "AABB",
        "BoundsInt",
        "Matrix4x4f", "Matrix4x4",
        "LayerMask", "BitField",
        "AnimationCurve",
        "Gradient", "GradientNEW",
        "GUIStyle"
    };

    /// <summary>
    /// Builds a stub schema from a live MonoBehaviour object using its MonoScript metadata and
    /// serialized TypeTree or dumped field dictionary.
    /// </summary>
    public static MonoBehaviourStubSchema BuildSchemaFromMonoBehaviour(
        MonoBehaviour behaviour,
        OrderedDictionary? dumpedFields = null)
    {
        ArgumentNullException.ThrowIfNull(behaviour);

        MonoScript? script = null;
        if (behaviour.m_Script != null)
        {
            behaviour.m_Script.TryGet(out script);
        }

        string fallbackName = !string.IsNullOrWhiteSpace(behaviour.m_Name)
            ? behaviour.m_Name
            : $"MonoBehaviour_{Math.Abs(behaviour.m_PathID)}";

        TypeTree? typeTree = behaviour.serializedType?.m_Type;
        if (typeTree != null && typeTree.m_Nodes != null && typeTree.m_Nodes.Count > 0)
        {
            return BuildSchemaFromTypeTree(script, typeTree, fallbackName);
        }

        OrderedDictionary? fields = dumpedFields;
        if (fields == null)
        {
            try
            {
                fields = behaviour.ToType();
            }
            catch
            {
                fields = null;
            }
        }

        string className = !string.IsNullOrWhiteSpace(script?.m_ClassName) ? script!.m_ClassName : fallbackName;
        return BuildSchemaFromOrderedDictionary(
            className,
            script?.m_Namespace,
            script?.m_AssemblyName,
            fields);
    }

    /// <summary>
    /// Builds a stub schema from MonoScript metadata and a Unity TypeTree.
    /// </summary>
    public static MonoBehaviourStubSchema BuildSchemaFromTypeTree(
        MonoScript? script,
        TypeTree? typeTree,
        string? fallbackClassName = null)
    {
        string className = !string.IsNullOrWhiteSpace(script?.m_ClassName)
            ? script!.m_ClassName
            : (!string.IsNullOrWhiteSpace(fallbackClassName) ? fallbackClassName! : DefaultClassName);

        var fields = new List<MonoBehaviourStubFieldDescriptor>();
        var nestedTypes = new Dictionary<string, MonoBehaviourStubNestedTypeDescriptor>(StringComparer.Ordinal);

        if (typeTree?.m_Nodes != null && typeTree.m_Nodes.Count > 0)
        {
            var nodes = typeTree.m_Nodes;
            int rootLevel = nodes[0].m_Level;
            int fieldLevel = rootLevel + 1;

            int index = 1;
            while (index < nodes.Count)
            {
                var node = nodes[index];
                int nextIndex = FindSubtreeEnd(nodes, index);

                if (node.m_Level == fieldLevel && !UnityBaseMonoBehaviourFields.Contains(node.m_Name))
                {
                    var descriptor = ParseTypeTreeField(nodes, index, nextIndex, nestedTypes);
                    if (descriptor != null)
                    {
                        fields.Add(descriptor);
                    }
                }

                index = nextIndex;
            }
        }

        return new MonoBehaviourStubSchema(
            ClassName: className,
            NamespaceName: script?.m_Namespace,
            AssemblyName: script?.m_AssemblyName,
            Fields: fields,
            NestedTypes: nestedTypes.Values.OrderBy(t => t.TypeName, StringComparer.Ordinal).ToList(),
            BaseClassName: DefaultBaseClassName);
    }

    /// <summary>
    /// Builds a stub schema from an OrderedDictionary produced by TypeTreeHelper.ReadType.
    /// </summary>
    public static MonoBehaviourStubSchema BuildSchemaFromOrderedDictionary(
        string className,
        string? namespaceName,
        string? assemblyName,
        OrderedDictionary? fields,
        string? baseClassName = null)
    {
        var fieldList = new List<MonoBehaviourStubFieldDescriptor>();
        var nestedTypes = new Dictionary<string, MonoBehaviourStubNestedTypeDescriptor>(StringComparer.Ordinal);

        if (fields != null)
        {
            foreach (DictionaryEntry entry in fields)
            {
                string key = entry.Key?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(key) || UnityBaseMonoBehaviourFields.Contains(key))
                {
                    continue;
                }

                var descriptor = InferFieldFromValue(key, entry.Value, nestedTypes);
                fieldList.Add(descriptor);
            }
        }

        return new MonoBehaviourStubSchema(
            ClassName: string.IsNullOrWhiteSpace(className) ? DefaultClassName : className,
            NamespaceName: namespaceName,
            AssemblyName: assemblyName,
            Fields: fieldList,
            NestedTypes: nestedTypes.Values.OrderBy(t => t.TypeName, StringComparer.Ordinal).ToList(),
            BaseClassName: string.IsNullOrWhiteSpace(baseClassName) ? DefaultBaseClassName : baseClassName!);
    }

    /// <summary>
    /// Generates an in-memory compilable C# stub preview and deterministic Unity .cs.meta content
    /// without touching the filesystem.
    /// </summary>
    public static MonoBehaviourStubResult GeneratePreview(MonoBehaviourStubSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var diagnostics = new List<string>();
        string rawClassName = string.IsNullOrWhiteSpace(schema.ClassName) ? DefaultClassName : schema.ClassName.Trim();
        string rawNamespace = (schema.NamespaceName ?? string.Empty).Trim();
        string rawAssembly = (schema.AssemblyName ?? string.Empty).Trim();
        string normalizedAssembly = UnityProjectGuidUtility.NormalizeAssemblyShortName(rawAssembly);
        if (string.IsNullOrWhiteSpace(normalizedAssembly))
        {
            normalizedAssembly = DefaultAssemblyFolder;
        }

        string safeClassName = SanitizeTypeIdentifier(rawClassName, DefaultClassName);
        if (!string.Equals(safeClassName, rawClassName, StringComparison.Ordinal))
        {
            diagnostics.Add($"Sanitized class name '{rawClassName}' to '{safeClassName}'.");
        }

        string safeNamespace = SanitizeNamespace(rawNamespace);
        if (!string.IsNullOrEmpty(rawNamespace) && !string.Equals(safeNamespace, rawNamespace, StringComparison.Ordinal))
        {
            diagnostics.Add($"Sanitized namespace '{rawNamespace}' to '{safeNamespace}'.");
        }

        string safeBaseClass = SanitizeBaseClassName(schema.BaseClassName);
        string deterministicGuid = UnityProjectGuidUtility.ComputeScriptGuid(
            rawAssembly,
            rawNamespace,
            rawClassName);
        string metaContent = UnityProjectGuidUtility.BuildMonoScriptMetaContent(deterministicGuid);

        // Build sanitized nested type lookup first so fields can reference them cleanly.
        var nestedTypeMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var orderedNestedTypes = new List<(string SafeName, IReadOnlyList<MonoBehaviourStubFieldDescriptor> Fields)>();
        var usedNestedNames = new HashSet<string>(StringComparer.Ordinal) { StripAtPrefix(safeClassName) };

        if (schema.NestedTypes != null)
        {
            foreach (var nested in schema.NestedTypes)
            {
                if (nested == null || string.IsNullOrWhiteSpace(nested.TypeName))
                {
                    continue;
                }

                string candidate = SanitizeTypeIdentifier(nested.TypeName, "NestedData");
                string uniqueName = DeduplicateIdentifier(candidate, usedNestedNames);
                nestedTypeMap[nested.TypeName.Trim()] = uniqueName;
                orderedNestedTypes.Add((uniqueName, nested.Fields ?? Array.Empty<MonoBehaviourStubFieldDescriptor>()));
            }
        }

        int fallbackCount = 0;
        var sb = new StringBuilder(1024);
        sb.Append("// Auto-generated structural MonoBehaviour stub for Unity project recovery.\n");
        sb.Append("// Assembly: ").Append(normalizedAssembly).Append('\n');
        sb.Append("// Script GUID: ").Append(deterministicGuid).Append('\n');
        sb.Append("using System;\n");
        sb.Append("using System.Collections.Generic;\n");
        sb.Append("using UnityEngine;\n\n");

        bool hasNamespace = !string.IsNullOrEmpty(safeNamespace);
        string classIndent = hasNamespace ? "    " : string.Empty;
        string memberIndent = classIndent + "    ";

        if (hasNamespace)
        {
            sb.Append("namespace ").Append(safeNamespace).Append("\n{\n");
        }

        sb.Append(classIndent)
            .Append("public class ")
            .Append(safeClassName)
            .Append(" : ")
            .Append(safeBaseClass)
            .Append('\n');
        sb.Append(classIndent).Append("{\n");

        var rootFields = schema.Fields ?? Array.Empty<MonoBehaviourStubFieldDescriptor>();
        var usedFieldNames = new HashSet<string>(StringComparer.Ordinal) { StripAtPrefix(safeClassName) };
        int emittedFieldCount = 0;

        foreach (var field in rootFields)
        {
            if (field == null)
            {
                continue;
            }

            EmitField(sb, memberIndent, field, nestedTypeMap, usedFieldNames, diagnostics, ref fallbackCount);
            emittedFieldCount++;
        }

        if (orderedNestedTypes.Count > 0)
        {
            if (emittedFieldCount > 0)
            {
                sb.Append('\n');
            }

            for (int i = 0; i < orderedNestedTypes.Count; i++)
            {
                var (nestedName, nestedFields) = orderedNestedTypes[i];
                sb.Append(memberIndent).Append("[System.Serializable]\n");
                sb.Append(memberIndent).Append("public class ").Append(nestedName).Append('\n');
                sb.Append(memberIndent).Append("{\n");

                var nestedUsedFields = new HashSet<string>(StringComparer.Ordinal) { StripAtPrefix(nestedName) };
                string nestedMemberIndent = memberIndent + "    ";
                foreach (var nestedField in nestedFields)
                {
                    if (nestedField == null)
                    {
                        continue;
                    }

                    EmitField(sb, nestedMemberIndent, nestedField, nestedTypeMap, nestedUsedFields, diagnostics, ref fallbackCount);
                }

                sb.Append(memberIndent).Append("}\n");
                if (i + 1 < orderedNestedTypes.Count)
                {
                    sb.Append('\n');
                }
            }
        }

        sb.Append(classIndent).Append("}\n");
        if (hasNamespace)
        {
            sb.Append("}\n");
        }

        string fileStem = StripAtPrefix(safeClassName);
        if (SafePathValidator.IsWindowsReservedDeviceName(fileStem))
        {
            fileStem = "_" + fileStem;
            diagnostics.Add($"Prefixed reserved file name stem '{safeClassName}' to '{fileStem}'.");
        }

        string fileName = fileStem + ".cs";
        string relativeAssetPath = BuildRelativeAssetPath(normalizedAssembly, safeNamespace, fileName);

        return new MonoBehaviourStubResult(
            ClassName: safeClassName,
            NamespaceName: safeNamespace,
            AssemblyName: normalizedAssembly,
            FileName: fileName,
            RelativeAssetPath: relativeAssetPath,
            MetaRelativeAssetPath: relativeAssetPath + ".meta",
            DeterministicGuid: deterministicGuid,
            CSharpSource: sb.ToString(),
            MetaFileContent: metaContent,
            FieldCount: emittedFieldCount,
            NestedTypeCount: orderedNestedTypes.Count,
            FallbackFieldCount: fallbackCount,
            Diagnostics: diagnostics);
    }

    private static void EmitField(
        StringBuilder sb,
        string indent,
        MonoBehaviourStubFieldDescriptor field,
        IReadOnlyDictionary<string, string> nestedTypeMap,
        HashSet<string> usedFieldNames,
        List<string> diagnostics,
        ref int fallbackCount)
    {
        string rawName = string.IsNullOrWhiteSpace(field.Name) ? "field" : field.Name.Trim();
        string baseIdentifier = SanitizeIdentifierCore(rawName, "field");
        string uniqueCore = DeduplicateIdentifier(baseIdentifier, usedFieldNames);
        string emittedName = EscapeKeyword(uniqueCore);

        if (!string.Equals(rawName, uniqueCore, StringComparison.Ordinal))
        {
            diagnostics.Add($"Mapped field '{rawName}' to C# identifier '{emittedName}'.");
        }

        string csharpType = ResolveFieldCSharpType(field, nestedTypeMap, diagnostics, rawName, ref fallbackCount);

        if (!field.IsPublic)
        {
            sb.Append(indent).Append("[UnityEngine.SerializeField]\n");
            sb.Append(indent).Append("private ").Append(csharpType).Append(' ').Append(emittedName).Append(";\n");
        }
        else
        {
            sb.Append(indent).Append("public ").Append(csharpType).Append(' ').Append(emittedName).Append(";\n");
        }
    }

    private static string ResolveFieldCSharpType(
        MonoBehaviourStubFieldDescriptor field,
        IReadOnlyDictionary<string, string> nestedTypeMap,
        List<string> diagnostics,
        string rawFieldName,
        ref int fallbackCount)
    {
        if (field.IsCollection)
        {
            string elementUnityType = !string.IsNullOrWhiteSpace(field.ElementUnityTypeName)
                ? field.ElementUnityTypeName!
                : field.UnityTypeName;
            string elementCSharp = MapSingleUnityType(elementUnityType, nestedTypeMap, out bool elementFallback);
            if (elementFallback)
            {
                fallbackCount++;
                diagnostics.Add($"Field '{rawFieldName}' collection element type '{elementUnityType}' fell back to '{elementCSharp}'.");
            }

            return field.UseListCollection
                ? $"System.Collections.Generic.List<{elementCSharp}>"
                : $"{elementCSharp}[]";
        }

        string mapped = MapSingleUnityType(field.UnityTypeName, nestedTypeMap, out bool usedFallback);
        if (usedFallback)
        {
            fallbackCount++;
            diagnostics.Add($"Field '{rawFieldName}' type '{field.UnityTypeName}' fell back to '{mapped}'.");
        }

        return mapped;
    }

    internal static string MapSingleUnityType(
        string? unityTypeName,
        IReadOnlyDictionary<string, string> nestedTypeMap,
        out bool usedFallback)
    {
        usedFallback = false;
        if (string.IsNullOrWhiteSpace(unityTypeName))
        {
            usedFallback = true;
            return "UnityEngine.Object";
        }

        string trimmed = unityTypeName.Trim();

        if (nestedTypeMap.TryGetValue(trimmed, out string? nestedSafeName))
        {
            return nestedSafeName;
        }

        // PPtr<$SomeType> or PPtr<SomeType>
        if (trimmed.StartsWith("PPtr<", StringComparison.Ordinal) && trimmed.EndsWith('>'))
        {
            string inner = trimmed.Substring(5, trimmed.Length - 6).Trim();
            if (inner.StartsWith('$'))
            {
                inner = inner.Substring(1);
            }

            if (KnownUnityEngineObjectTypes.TryGetValue(inner, out string? knownUnityType))
            {
                return knownUnityType;
            }

            return "UnityEngine.Object";
        }

        switch (trimmed)
        {
            case "SInt32":
            case "int":
            case "Int32":
            case "Type*":
                return "int";
            case "SInt64":
            case "long":
            case "long long":
            case "Int64":
                return "long";
            case "UInt32":
            case "unsigned int":
            case "uint":
            case "UInt":
                return "uint";
            case "UInt64":
            case "unsigned long long":
            case "ulong":
            case "FileSize":
                return "ulong";
            case "SInt16":
            case "short":
            case "Int16":
                return "short";
            case "UInt16":
            case "unsigned short":
            case "ushort":
                return "ushort";
            case "SInt8":
            case "sbyte":
            case "SByte":
                return "sbyte";
            case "UInt8":
            case "unsigned char":
            case "byte":
            case "Byte":
            case "char":
                return "byte";
            case "float":
            case "Single":
                return "float";
            case "double":
            case "Double":
                return "double";
            case "bool":
            case "Boolean":
                return "bool";
            case "string":
            case "String":
                return "string";
            case "Vector2f":
            case "Vector2":
            case "float2":
                return "UnityEngine.Vector2";
            case "Vector3f":
            case "Vector3":
            case "float3":
                return "UnityEngine.Vector3";
            case "Vector4f":
            case "Vector4":
            case "float4":
                return "UnityEngine.Vector4";
            case "Vector2Int":
            case "int2":
                return "UnityEngine.Vector2Int";
            case "Vector3Int":
            case "int3":
                return "UnityEngine.Vector3Int";
            case "Quaternionf":
            case "Quaternion":
                return "UnityEngine.Quaternion";
            case "ColorRGBA":
            case "Color":
                return "UnityEngine.Color";
            case "Color32":
                return "UnityEngine.Color32";
            case "Rectf":
            case "Rect":
                return "UnityEngine.Rect";
            case "RectInt":
                return "UnityEngine.RectInt";
            case "Bounds":
            case "AABB":
                return "UnityEngine.Bounds";
            case "BoundsInt":
                return "UnityEngine.BoundsInt";
            case "Matrix4x4f":
            case "Matrix4x4":
                return "UnityEngine.Matrix4x4";
            case "LayerMask":
            case "BitField":
                return "UnityEngine.LayerMask";
            case "AnimationCurve":
                return "UnityEngine.AnimationCurve";
            case "Gradient":
            case "GradientNEW":
                return "UnityEngine.Gradient";
            case "GUIStyle":
                return "UnityEngine.GUIStyle";
            case "UnityEngine.Object":
                return "UnityEngine.Object";
        }

        if (KnownUnityEngineObjectTypes.TryGetValue(trimmed, out string? directUnityType))
        {
            return directUnityType;
        }

        usedFallback = true;
        return "UnityEngine.Object";
    }

    private static MonoBehaviourStubFieldDescriptor? ParseTypeTreeField(
        List<TypeTreeNode> nodes,
        int nodeIndex,
        int subtreeEnd,
        Dictionary<string, MonoBehaviourStubNestedTypeDescriptor> nestedTypes)
    {
        var node = nodes[nodeIndex];
        string fieldName = node.m_Name;
        string typeName = node.m_Type;
        bool isPublic = !fieldName.StartsWith("_", StringComparison.Ordinal);

        // Collection pattern: vector -> Array -> [size, data] OR direct Array -> [size, data]
        if (IsCollectionNode(nodes, nodeIndex, subtreeEnd, out int dataNodeIndex, out int dataSubtreeEnd))
        {
            var dataNode = nodes[dataNodeIndex];
            string elementTypeName = dataNode.m_Type;

            if (ShouldTreatAsNestedType(nodes, dataNodeIndex, dataSubtreeEnd))
            {
                RegisterNestedTypeFromTypeTree(nodes, dataNodeIndex, dataSubtreeEnd, nestedTypes);
            }

            bool useList = string.Equals(typeName, "vector", StringComparison.Ordinal)
                || string.Equals(typeName, "set", StringComparison.Ordinal);
            return new MonoBehaviourStubFieldDescriptor(
                Name: fieldName,
                UnityTypeName: typeName,
                IsCollection: true,
                UseListCollection: useList,
                ElementUnityTypeName: elementTypeName,
                IsPublic: isPublic);
        }

        if (ShouldTreatAsNestedType(nodes, nodeIndex, subtreeEnd))
        {
            RegisterNestedTypeFromTypeTree(nodes, nodeIndex, subtreeEnd, nestedTypes);
        }

        return new MonoBehaviourStubFieldDescriptor(
            Name: fieldName,
            UnityTypeName: typeName,
            IsCollection: false,
            UseListCollection: false,
            ElementUnityTypeName: null,
            IsPublic: isPublic);
    }

    private static bool IsCollectionNode(
        List<TypeTreeNode> nodes,
        int nodeIndex,
        int subtreeEnd,
        out int dataNodeIndex,
        out int dataSubtreeEnd)
    {
        dataNodeIndex = -1;
        dataSubtreeEnd = -1;

        var node = nodes[nodeIndex];
        if (string.Equals(node.m_Type, "string", StringComparison.Ordinal))
        {
            return false;
        }

        int arrayIndex = -1;
        if ((node.m_TypeFlags & 1) != 0 || string.Equals(node.m_Type, "Array", StringComparison.Ordinal))
        {
            arrayIndex = nodeIndex;
        }
        else if (nodeIndex + 1 < subtreeEnd)
        {
            var child = nodes[nodeIndex + 1];
            if ((child.m_TypeFlags & 1) != 0 || string.Equals(child.m_Type, "Array", StringComparison.Ordinal))
            {
                arrayIndex = nodeIndex + 1;
            }
        }

        if (arrayIndex < 0)
        {
            return false;
        }

        int arrayLevel = nodes[arrayIndex].m_Level;
        int cursor = arrayIndex + 1;
        while (cursor < subtreeEnd)
        {
            int childEnd = FindSubtreeEnd(nodes, cursor);
            if (nodes[cursor].m_Level == arrayLevel + 1
                && string.Equals(nodes[cursor].m_Name, "data", StringComparison.Ordinal))
            {
                dataNodeIndex = cursor;
                dataSubtreeEnd = childEnd;
                return true;
            }

            cursor = childEnd;
        }

        return false;
    }

    private static bool ShouldTreatAsNestedType(List<TypeTreeNode> nodes, int nodeIndex, int subtreeEnd)
    {
        if (nodeIndex + 1 >= subtreeEnd)
        {
            return false;
        }

        string typeName = nodes[nodeIndex].m_Type;
        if (string.IsNullOrWhiteSpace(typeName)
            || string.Equals(typeName, "string", StringComparison.Ordinal)
            || typeName.StartsWith("PPtr<", StringComparison.Ordinal)
            || UnityIntrinsicValueTypes.Contains(typeName)
            || KnownUnityEngineObjectTypes.ContainsKey(typeName))
        {
            return false;
        }

        return true;
    }

    private static void RegisterNestedTypeFromTypeTree(
        List<TypeTreeNode> nodes,
        int nodeIndex,
        int subtreeEnd,
        Dictionary<string, MonoBehaviourStubNestedTypeDescriptor> nestedTypes)
    {
        var root = nodes[nodeIndex];
        string typeName = root.m_Type;
        if (nestedTypes.ContainsKey(typeName))
        {
            return;
        }

        // Reserve key to break any theoretical recursive cycle.
        nestedTypes[typeName] = new MonoBehaviourStubNestedTypeDescriptor(typeName, Array.Empty<MonoBehaviourStubFieldDescriptor>());

        var childFields = new List<MonoBehaviourStubFieldDescriptor>();
        int childLevel = root.m_Level + 1;
        int cursor = nodeIndex + 1;
        while (cursor < subtreeEnd)
        {
            int childEnd = FindSubtreeEnd(nodes, cursor);
            if (nodes[cursor].m_Level == childLevel)
            {
                var field = ParseTypeTreeField(nodes, cursor, childEnd, nestedTypes);
                if (field != null)
                {
                    childFields.Add(field);
                }
            }

            cursor = childEnd;
        }

        nestedTypes[typeName] = new MonoBehaviourStubNestedTypeDescriptor(typeName, childFields);
    }

    private static int FindSubtreeEnd(List<TypeTreeNode> nodes, int startIndex)
    {
        int baseLevel = nodes[startIndex].m_Level;
        int i = startIndex + 1;
        while (i < nodes.Count && nodes[i].m_Level > baseLevel)
        {
            i++;
        }

        return i;
    }

    private static MonoBehaviourStubFieldDescriptor InferFieldFromValue(
        string fieldName,
        object? value,
        Dictionary<string, MonoBehaviourStubNestedTypeDescriptor> nestedTypes)
    {
        bool isPublic = !fieldName.StartsWith("_", StringComparison.Ordinal);

        if (value is null)
        {
            return new MonoBehaviourStubFieldDescriptor(fieldName, "UnityEngine.Object", IsPublic: isPublic);
        }

        if (value is string)
        {
            return new MonoBehaviourStubFieldDescriptor(fieldName, "string", IsPublic: isPublic);
        }

        if (value is byte[])
        {
            return new MonoBehaviourStubFieldDescriptor(fieldName, "Array", IsCollection: true, UseListCollection: false, ElementUnityTypeName: "byte", IsPublic: isPublic);
        }

        if (value is OrderedDictionary dict)
        {
            string inferred = InferOrderedDictionaryType(fieldName, dict, nestedTypes);
            return new MonoBehaviourStubFieldDescriptor(fieldName, inferred, IsPublic: isPublic);
        }

        if (value is IList list)
        {
            string elementType = "UnityEngine.Object";
            if (list.Count > 0)
            {
                var first = list[0];
                if (first is OrderedDictionary firstDict)
                {
                    elementType = InferOrderedDictionaryType(fieldName + "Item", firstDict, nestedTypes);
                }
                else
                {
                    elementType = InferPrimitiveTypeName(first);
                }
            }

            return new MonoBehaviourStubFieldDescriptor(
                Name: fieldName,
                UnityTypeName: "vector",
                IsCollection: true,
                UseListCollection: true,
                ElementUnityTypeName: elementType,
                IsPublic: isPublic);
        }

        return new MonoBehaviourStubFieldDescriptor(fieldName, InferPrimitiveTypeName(value), IsPublic: isPublic);
    }

    private static string InferOrderedDictionaryType(
        string hintName,
        OrderedDictionary dict,
        Dictionary<string, MonoBehaviourStubNestedTypeDescriptor> nestedTypes)
    {
        if (dict.Count == 2 && dict.Contains("m_FileID") && dict.Contains("m_PathID"))
        {
            return "PPtr<$Object>";
        }

        if (dict.Count == 2 && dict.Contains("x") && dict.Contains("y"))
        {
            return "Vector2f";
        }

        if (dict.Count == 3 && dict.Contains("x") && dict.Contains("y") && dict.Contains("z"))
        {
            return "Vector3f";
        }

        if (dict.Count == 4 && dict.Contains("x") && dict.Contains("y") && dict.Contains("z") && dict.Contains("w"))
        {
            return "Vector4f";
        }

        if (dict.Count == 4 && dict.Contains("r") && dict.Contains("g") && dict.Contains("b") && dict.Contains("a"))
        {
            return "ColorRGBA";
        }

        if (dict.Count == 4 && dict.Contains("x") && dict.Contains("y") && dict.Contains("width") && dict.Contains("height"))
        {
            return "Rectf";
        }

        string nestedTypeName = SanitizeTypeIdentifier(hintName + "Data", "NestedData");
        if (!nestedTypes.ContainsKey(nestedTypeName))
        {
            nestedTypes[nestedTypeName] = new MonoBehaviourStubNestedTypeDescriptor(nestedTypeName, Array.Empty<MonoBehaviourStubFieldDescriptor>());
            var fields = new List<MonoBehaviourStubFieldDescriptor>();
            foreach (DictionaryEntry entry in dict)
            {
                string key = entry.Key?.ToString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(key))
                {
                    fields.Add(InferFieldFromValue(key, entry.Value, nestedTypes));
                }
            }

            nestedTypes[nestedTypeName] = new MonoBehaviourStubNestedTypeDescriptor(nestedTypeName, fields);
        }

        return nestedTypeName;
    }

    private static string InferPrimitiveTypeName(object? value) => value switch
    {
        int => "int",
        long => "long",
        uint => "uint",
        ulong => "ulong",
        short => "short",
        ushort => "ushort",
        sbyte => "sbyte",
        byte => "byte",
        float => "float",
        double => "double",
        bool => "bool",
        string => "string",
        _ => "UnityEngine.Object"
    };

    private static string BuildRelativeAssetPath(string assemblyFolder, string safeNamespace, string fileName)
    {
        var segments = new List<string> { "Assets", "Scripts", "Generated", SanitizePathSegment(assemblyFolder, DefaultAssemblyFolder) };
        if (!string.IsNullOrEmpty(safeNamespace))
        {
            foreach (string part in safeNamespace.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                segments.Add(SanitizePathSegment(StripAtPrefix(part), "Namespace"));
            }
        }

        segments.Add(fileName);
        return SafePathValidator.NormalizeRelativePath(string.Join('/', segments));
    }

    private static string SanitizePathSegment(string raw, string fallback)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }

        string result = sb.ToString().Trim('.');
        if (string.IsNullOrWhiteSpace(result) || SafePathValidator.IsWindowsReservedDeviceName(result))
        {
            return fallback;
        }

        return result;
    }

    internal static string SanitizeTypeIdentifier(string? raw, string fallback)
    {
        string core = SanitizeIdentifierCore(raw, fallback);
        return EscapeKeyword(core);
    }

    internal static string SanitizeNamespace(string? rawNamespace)
    {
        if (string.IsNullOrWhiteSpace(rawNamespace))
        {
            return string.Empty;
        }

        var parts = rawNamespace.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var sanitized = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            string core = SanitizeIdentifierCore(part, "Ns");
            sanitized.Add(EscapeKeyword(core));
        }

        return string.Join('.', sanitized);
    }

    private static string SanitizeBaseClassName(string? rawBase)
    {
        if (string.IsNullOrWhiteSpace(rawBase))
        {
            return DefaultBaseClassName;
        }

        var parts = rawBase.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return DefaultBaseClassName;
        }

        var sanitized = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            sanitized.Add(EscapeKeyword(SanitizeIdentifierCore(part, "Base")));
        }

        return string.Join('.', sanitized);
    }

    private static string SanitizeIdentifierCore(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        string trimmed = raw.Trim();
        var sb = new StringBuilder(trimmed.Length + 1);
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }

        if (sb.Length == 0)
        {
            return fallback;
        }

        if (char.IsDigit(sb[0]))
        {
            sb.Insert(0, '_');
        }

        string candidate = sb.ToString();
        bool allUnderscores = true;
        for (int i = 0; i < candidate.Length; i++)
        {
            if (candidate[i] != '_')
            {
                allUnderscores = false;
                break;
            }
        }

        return allUnderscores ? fallback : candidate;
    }

    private static string DeduplicateIdentifier(string candidate, HashSet<string> used)
    {
        string bare = StripAtPrefix(candidate);
        if (used.Add(bare))
        {
            return candidate;
        }

        for (int suffix = 2; suffix < int.MaxValue; suffix++)
        {
            string next = string.Create(CultureInfo.InvariantCulture, $"{bare}_{suffix}");
            if (used.Add(next))
            {
                return next;
            }
        }

        return bare + "_dup";
    }

    private static string EscapeKeyword(string identifier)
    {
        string bare = StripAtPrefix(identifier);
        return CSharpKeywords.Contains(bare) ? "@" + bare : bare;
    }

    private static string StripAtPrefix(string identifier)
    {
        return identifier.StartsWith('@') ? identifier.Substring(1) : identifier;
    }
}
