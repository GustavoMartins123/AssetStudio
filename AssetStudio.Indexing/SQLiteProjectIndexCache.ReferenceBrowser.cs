#nullable enable
using System;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing;

public partial class SQLiteProjectIndexCache
{
    private static void EnsureReferenceLookupIndexes(SqliteConnection conn, SqliteTransaction? tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_ref_material_texture ON MaterialTextures(ProjectId, TextureAssetUniqueID);
            CREATE INDEX IF NOT EXISTS idx_ref_material_parent ON MaterialCache(ProjectId, ParentMaterialAssetUniqueID);
            CREATE INDEX IF NOT EXISTS idx_ref_mesh_material ON MeshMaterials(ProjectId, MaterialAssetUniqueID);
            CREATE INDEX IF NOT EXISTS idx_ref_mesh_renderer ON MeshRenderers(ProjectId, RendererAssetUniqueID);
            CREATE INDEX IF NOT EXISTS idx_ref_mesh_object ON MeshRenderers(ProjectId, GameObjectAssetUniqueID);
            CREATE INDEX IF NOT EXISTS idx_ref_clip_animator ON AnimationClipTargets(ProjectId, AnimatorAssetUniqueID);
            CREATE INDEX IF NOT EXISTS idx_ref_model_root ON ModelGroups(ProjectId, RootGameObjectAssetUniqueID);
            """;
        cmd.ExecuteNonQuery();
    }

    // Each declaration defines both directions. Only the selected node's immediate
    // neighbors are copied. No scan of all project objects or recursive tree expansion.
    private static readonly (string Table, string Source, string Target, string Label)[] ReferenceRelations =
    {
        ("AssetEdges e", "e.SourceAssetUniqueID", "e.TargetAssetUniqueID", "ref_relation(e.EdgeKind,e.SlotName,e.SlotIndex)"),
        ("MaterialTextures e", "e.MaterialAssetUniqueID", "e.TextureAssetUniqueID",
            "ref_relation(CASE WHEN e.IsMainTexture THEN 'Main Texture' ELSE 'Texture' END,e.SlotName,-1)"),
        ("MaterialCache e", "e.MaterialAssetUniqueID", "e.MainTextureAssetUniqueID", "ref_relation('Main Texture',e.MainTextureSlotName,-1)"),
        ("MaterialCache e", "e.MaterialAssetUniqueID", "e.ParentMaterialAssetUniqueID", "'Parent material'"),
        ("MeshMaterials e", "e.MeshAssetUniqueID", "e.MaterialAssetUniqueID", "'SubMesh ' || e.SubMeshIndex || ' Material'"),
        ("MeshMaterialResolvedCache e", "e.MeshAssetUniqueID", "e.MaterialAssetUniqueID", "'SubMesh ' || e.SubMeshIndex || ' Material'"),
        ("MeshRenderers e", "e.RendererAssetUniqueID", "e.MeshAssetUniqueID", "'Mesh Renderer'"),
        ("MeshRenderers e", "e.GameObjectAssetUniqueID", "e.MeshAssetUniqueID", "'via ' || e.RendererType"),
        ("AnimationClipTargets e", "e.ClipAssetUniqueID", "e.AvatarAssetUniqueID", "ref_relation('Target Avatar',e.RelationKind,e.MatchScore)"),
        ("AnimationClipTargets e", "e.ClipAssetUniqueID", "e.MeshAssetUniqueID", "ref_relation('Target Mesh',e.RelationKind,e.MatchScore)"),
        ("AnimationClipTargets e", "e.ClipAssetUniqueID", "e.AnimatorAssetUniqueID", "ref_relation('Target Animator',e.RelationKind,e.MatchScore)"),
        ("CompositeAssets e", "e.AnimatorAssetUniqueID", "e.AvatarAssetUniqueID", "'Animator (' || e.DisplayName || ')'"),
        ("CompositeAssets e", "e.RootGameObjectAssetUniqueID", "e.AvatarAssetUniqueID", "'ModelGroup Root (' || e.DisplayName || ')'"),
        (CompositeParts, "e.AvatarAssetUniqueID", "p.MeshAssetUniqueID", "'ModelGroup Part (' || e.DisplayName || ')'"),
        (CompositeParts, "e.AnimatorAssetUniqueID", "p.MeshAssetUniqueID", "'ModelGroup Part (' || e.DisplayName || ')'"),
        (CompositeParts, "e.RootGameObjectAssetUniqueID", "p.MeshAssetUniqueID", "'ModelGroup Part (' || e.DisplayName || ')'"),
        (ModelParts, "e.AvatarAssetUniqueID", "p.MeshAssetUniqueID", "'ModelGroup Part (' || e.GroupName || ')'"),
        (ModelParts, "e.AnimatorAssetUniqueID", "p.MeshAssetUniqueID", "'ModelGroup Part (' || e.GroupName || ')'"),
        (ModelParts, "e.RootGameObjectAssetUniqueID", "p.MeshAssetUniqueID", "'ModelGroup Part (' || e.GroupName || ')'")
    };

    private const string CompositeParts = "CompositeAssets e JOIN CompositeAssetParts p ON p.ProjectId=e.ProjectId AND p.CompositeAssetUniqueID=e.CompositeAssetUniqueID";
    private const string ModelParts = "ModelGroups e JOIN ModelGroupMeshes p ON p.ProjectId=e.ProjectId AND p.GroupAssetUniqueID=e.GroupAssetUniqueID";

    private static readonly string[] ReferenceInsertStatements = BuildReferenceInsertStatements();

    private static string[] BuildReferenceInsertStatements()
    {
        var statements = new string[ReferenceRelations.Length];
        for (int i = 0; i < ReferenceRelations.Length; i++)
        {
            var (table, source, target, label) = ReferenceRelations[i];
            // Names and expressions come exclusively from the static declaration array above.
            statements[i] = $"""
                INSERT OR IGNORE INTO temp.Links
                SELECT 0, {source}, {label} FROM {table}
                WHERE e.ProjectId=$project AND {target}=$asset AND {source}<>'' AND {source}<>$asset
                UNION ALL
                SELECT 1, {target}, {label} FROM {table}
                WHERE e.ProjectId=$project AND {source}=$asset AND {target}<>'' AND {target}<>$asset
                """;
        }

        return statements;
    }

    public AssetReferenceBrowser OpenReferenceBrowser(string folderPath, string signature, string assetUniqueId,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(signature);
        ArgumentException.ThrowIfNullOrWhiteSpace(assetUniqueId);
        token.ThrowIfCancellationRequested();

        // Borrow from the managed read pool. TEMP tables are private to this lease and dropped on disposal.
        var lease = RentReadConnection(GetDbPath(folderPath));
        var browser = new AssetReferenceBrowser(lease);
        try
        {
            var conn = browser.Connection;
            conn.CreateFunction<string, string, int, string>("ref_relation", FormatEdgeRelation, isDeterministic: true);
            using var tx = conn.BeginTransaction(deferred: true);
            var projectId = FindProjectId(conn, tx, folderPath, signature, _caseSensitivePaths)
                ?? throw new InvalidOperationException("No project index matches the current folder and signature.");
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            cmd.Parameters.Add("$asset", SqliteType.Text).Value = assetUniqueId;
            cmd.CommandText = "SELECT 1 FROM Assets WHERE ProjectId=$project AND UniqueID=$asset";
            cmd.Prepare();
            if (cmd.ExecuteScalar() is null)
                throw new InvalidOperationException($"The selected asset is missing from the project index: {assetUniqueId}");

            for (int i = 0; i < ReferenceInsertStatements.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                cmd.CommandText = ReferenceInsertStatements[i];
                cmd.Prepare();
                cmd.ExecuteNonQuery();
            }

            // Group by exact, file-scoped ID before pagination. Preserve all distinct slots.
            cmd.CommandText = """
                INSERT INTO temp.Neighbors
                SELECT l.Direction, l.Id, IFNULL(a.Name,''), IFNULL(a.Type,0), IFNULL(a.PathID,0),
                       IFNULL(f.SerializedFileName,''), IFNULL(group_concat(l.Relation, ', '),'')
                FROM temp.Links l
                LEFT JOIN Assets a ON a.ProjectId=$project AND a.UniqueID=l.Id
                LEFT JOIN SourceFiles f ON f.ProjectId=$project AND f.Id=a.SourceFileId
                GROUP BY l.Direction, l.Id;
                """;
            cmd.Prepare();
            cmd.ExecuteNonQuery();
            browser.Finish(tx, token);
            return browser;
        }
        catch
        {
            browser.Dispose();
            throw;
        }
    }
}
