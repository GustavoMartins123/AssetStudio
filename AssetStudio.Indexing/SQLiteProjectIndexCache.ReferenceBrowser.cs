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

    // Each declaration defines both directions with explicit classification metadata.
    // Derived cache tables only supply rows absent from their primary raw table.
    private sealed record ReferenceRelationSpec(
        string Table,
        string Source,
        string Target,
        string Label,
        string EvidenceKindExpr,
        string ResolutionStatusExpr,
        string IsResolvedExpr,
        string ConfidenceExpr,
        string ExtraPredicate = "");

    private static readonly ReferenceRelationSpec[] ReferenceRelations =
    {
        new(
            "AssetEdges e",
            "e.SourceAssetUniqueID",
            "e.TargetAssetUniqueID",
            "ref_relation(e.EdgeKind,e.SlotName,e.SlotIndex)",
            "1",
            "CASE WHEN e.IsResolved<>0 THEN 0 ELSE 1 END",
            "CASE WHEN e.IsResolved<>0 THEN 1 ELSE 0 END",
            "CASE WHEN e.IsResolved<>0 THEN 1.0 ELSE 0.0 END"),
        new(
            "MaterialTextures e",
            "e.MaterialAssetUniqueID",
            "e.TextureAssetUniqueID",
            "ref_relation(CASE WHEN e.IsMainTexture THEN 'Main Texture' ELSE 'Texture' END,e.SlotName,-1)",
            "1",
            "CASE WHEN e.IsResolved<>0 THEN 0 ELSE 1 END",
            "CASE WHEN e.IsResolved<>0 THEN 1 ELSE 0 END",
            "CASE WHEN e.IsResolved<>0 THEN 1.0 ELSE 0.0 END"),
        new(
            "MaterialCache e",
            "e.MaterialAssetUniqueID",
            "e.MainTextureAssetUniqueID",
            "ref_relation('Main Texture',e.MainTextureSlotName,-1)",
            "1",
            "0",
            "1",
            "1.0",
            " AND NOT EXISTS (SELECT 1 FROM MaterialTextures mt WHERE mt.ProjectId=e.ProjectId AND mt.MaterialAssetUniqueID=e.MaterialAssetUniqueID AND mt.TextureAssetUniqueID=e.MainTextureAssetUniqueID AND mt.IsMainTexture<>0)"),
        new(
            "MaterialCache e",
            "e.MaterialAssetUniqueID",
            "e.ParentMaterialAssetUniqueID",
            "'Parent material'",
            "1",
            "0",
            "1",
            "1.0"),
        new(
            "MeshMaterials e",
            "e.MeshAssetUniqueID",
            "e.MaterialAssetUniqueID",
            "'SubMesh ' || e.SubMeshIndex || ' Material'",
            "CASE WHEN e.RendererType='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "1.0"),
        new(
            "MeshMaterialResolvedCache e",
            "e.MeshAssetUniqueID",
            "e.MaterialAssetUniqueID",
            "'SubMesh ' || e.SubMeshIndex || ' Material'",
            "CASE WHEN e.RendererType='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "1.0",
            " AND NOT EXISTS (SELECT 1 FROM MeshMaterials mm WHERE mm.ProjectId=e.ProjectId AND mm.MeshAssetUniqueID=e.MeshAssetUniqueID AND mm.MaterialAssetUniqueID=e.MaterialAssetUniqueID AND mm.SubMeshIndex=e.SubMeshIndex)"),
        new(
            "MeshRenderers e",
            "e.RendererAssetUniqueID",
            "e.MeshAssetUniqueID",
            "'Mesh Renderer'",
            "1",
            "0",
            "1",
            "1.0"),
        new(
            "MeshRenderers e",
            "e.GameObjectAssetUniqueID",
            "e.MeshAssetUniqueID",
            "'via ' || e.RendererType",
            "1",
            "0",
            "1",
            "1.0"),
        new(
            "AnimationClipTargets e",
            "e.ClipAssetUniqueID",
            "e.AvatarAssetUniqueID",
            "ref_relation('Target Avatar',e.RelationKind,e.MatchScore)",
            "CASE WHEN e.RelationKind COLLATE NOCASE IN ('AnimatorController','AnimatorOverrideController','LegacyAnimation','Animation') THEN 1 WHEN e.RelationKind='Container' COLLATE NOCASE THEN 6 ELSE 5 END",
            "0",
            "1",
            "CASE WHEN e.MatchScore<=0 THEN 0.0 WHEN e.MatchScore>=10000 THEN 1.0 ELSE e.MatchScore/10000.0 END"),
        new(
            "AnimationClipTargets e",
            "e.ClipAssetUniqueID",
            "e.MeshAssetUniqueID",
            "ref_relation('Target Mesh',e.RelationKind,e.MatchScore)",
            "CASE WHEN e.RelationKind COLLATE NOCASE IN ('AnimatorController','AnimatorOverrideController','LegacyAnimation','Animation') THEN 1 WHEN e.RelationKind='Container' COLLATE NOCASE THEN 6 ELSE 5 END",
            "0",
            "1",
            "CASE WHEN e.MatchScore<=0 THEN 0.0 WHEN e.MatchScore>=10000 THEN 1.0 ELSE e.MatchScore/10000.0 END"),
        new(
            "AnimationClipTargets e",
            "e.ClipAssetUniqueID",
            "e.AnimatorAssetUniqueID",
            "ref_relation('Target Animator',e.RelationKind,e.MatchScore)",
            "CASE WHEN e.RelationKind COLLATE NOCASE IN ('AnimatorController','AnimatorOverrideController','LegacyAnimation','Animation') THEN 1 WHEN e.RelationKind='Container' COLLATE NOCASE THEN 6 ELSE 5 END",
            "0",
            "1",
            "CASE WHEN e.MatchScore<=0 THEN 0.0 WHEN e.MatchScore>=10000 THEN 1.0 ELSE e.MatchScore/10000.0 END"),
        new(
            "CompositeAssets e",
            "e.AnimatorAssetUniqueID",
            "e.AvatarAssetUniqueID",
            "'Animator (' || e.DisplayName || ')'",
            "CASE WHEN e.CompositeKind='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "CASE WHEN e.Confidence<=0 THEN 0.0 WHEN e.Confidence>=100 THEN 1.0 ELSE e.Confidence/100.0 END"),
        new(
            "CompositeAssets e",
            "e.RootGameObjectAssetUniqueID",
            "e.AvatarAssetUniqueID",
            "'ModelGroup Root (' || e.DisplayName || ')'",
            "CASE WHEN e.CompositeKind='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "CASE WHEN e.Confidence<=0 THEN 0.0 WHEN e.Confidence>=100 THEN 1.0 ELSE e.Confidence/100.0 END"),
        new(
            CompositeParts,
            "e.AvatarAssetUniqueID",
            "p.MeshAssetUniqueID",
            "'ModelGroup Part (' || e.DisplayName || ')'",
            "CASE WHEN e.CompositeKind='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "CASE WHEN p.Confidence<=0 THEN 0.0 WHEN p.Confidence>=100 THEN 1.0 ELSE p.Confidence/100.0 END"),
        new(
            CompositeParts,
            "e.AnimatorAssetUniqueID",
            "p.MeshAssetUniqueID",
            "'ModelGroup Part (' || e.DisplayName || ')'",
            "CASE WHEN e.CompositeKind='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "CASE WHEN p.Confidence<=0 THEN 0.0 WHEN p.Confidence>=100 THEN 1.0 ELSE p.Confidence/100.0 END"),
        new(
            CompositeParts,
            "e.RootGameObjectAssetUniqueID",
            "p.MeshAssetUniqueID",
            "'ModelGroup Part (' || e.DisplayName || ')'",
            "CASE WHEN e.CompositeKind='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "CASE WHEN p.Confidence<=0 THEN 0.0 WHEN p.Confidence>=100 THEN 1.0 ELSE p.Confidence/100.0 END"),
        new(
            ModelParts,
            "e.AvatarAssetUniqueID",
            "p.MeshAssetUniqueID",
            "'ModelGroup Part (' || e.GroupName || ')'",
            "CASE WHEN e.GroupKind='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "CASE WHEN p.Confidence<=0 THEN 0.0 WHEN p.Confidence>=100 THEN 1.0 ELSE p.Confidence/100.0 END"),
        new(
            ModelParts,
            "e.AnimatorAssetUniqueID",
            "p.MeshAssetUniqueID",
            "'ModelGroup Part (' || e.GroupName || ')'",
            "CASE WHEN e.GroupKind='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "CASE WHEN p.Confidence<=0 THEN 0.0 WHEN p.Confidence>=100 THEN 1.0 ELSE p.Confidence/100.0 END"),
        new(
            ModelParts,
            "e.RootGameObjectAssetUniqueID",
            "p.MeshAssetUniqueID",
            "'ModelGroup Part (' || e.GroupName || ')'",
            "CASE WHEN e.GroupKind='Container' COLLATE NOCASE THEN 6 ELSE 1 END",
            "0",
            "1",
            "CASE WHEN p.Confidence<=0 THEN 0.0 WHEN p.Confidence>=100 THEN 1.0 ELSE p.Confidence/100.0 END")
    };

    private const string CompositeParts = "CompositeAssets e JOIN CompositeAssetParts p ON p.ProjectId=e.ProjectId AND p.CompositeAssetUniqueID=e.CompositeAssetUniqueID";
    private const string ModelParts = "ModelGroups e JOIN ModelGroupMeshes p ON p.ProjectId=e.ProjectId AND p.GroupAssetUniqueID=e.GroupAssetUniqueID";

    private static readonly Lazy<string[]> ReferenceInsertStatementsLazy = new(BuildReferenceInsertStatements);

    private static string[] BuildReferenceInsertStatements()
    {
        var statements = new string[ReferenceRelations.Length];
        for (int i = 0; i < ReferenceRelations.Length; i++)
        {
            var spec = ReferenceRelations[i];
            var rankSql = AssetReferenceBrowser.BuildLinkRankSql(
                spec.EvidenceKindExpr,
                spec.ResolutionStatusExpr,
                spec.IsResolvedExpr,
                spec.ConfidenceExpr);
            // Names and expressions come exclusively from the static declaration array above.
            statements[i] = $"""
                INSERT INTO temp.Links
                    (Direction, Id, Relation, EvidenceKind, ResolutionStatus, IsResolved, Confidence, RankKey)
                SELECT * FROM (
                    SELECT 0 AS Direction, {spec.Source} AS Id, {spec.Label} AS Relation,
                           {spec.EvidenceKindExpr} AS EvidenceKind, {spec.ResolutionStatusExpr} AS ResolutionStatus,
                           {spec.IsResolvedExpr} AS IsResolved, {spec.ConfidenceExpr} AS Confidence,
                           {rankSql} AS RankKey
                    FROM {spec.Table}
                    WHERE e.ProjectId=$project AND {spec.Target}=$asset AND {spec.Source}<>'' AND {spec.Source}<>$asset{spec.ExtraPredicate}
                    UNION ALL
                    SELECT 1 AS Direction, {spec.Target} AS Id, {spec.Label} AS Relation,
                           {spec.EvidenceKindExpr} AS EvidenceKind, {spec.ResolutionStatusExpr} AS ResolutionStatus,
                           {spec.IsResolvedExpr} AS IsResolved, {spec.ConfidenceExpr} AS Confidence,
                           {rankSql} AS RankKey
                    FROM {spec.Table}
                    WHERE e.ProjectId=$project AND {spec.Source}=$asset AND {spec.Target}<>'' AND {spec.Target}<>$asset{spec.ExtraPredicate}
                ) WHERE true
                ON CONFLICT(Direction, Id, Relation) DO UPDATE SET
                    EvidenceKind = excluded.EvidenceKind,
                    ResolutionStatus = excluded.ResolutionStatus,
                    IsResolved = excluded.IsResolved,
                    Confidence = excluded.Confidence,
                    RankKey = excluded.RankKey
                WHERE excluded.RankKey < Links.RankKey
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

            var referenceInsertStatements = ReferenceInsertStatementsLazy.Value;
            for (int i = 0; i < referenceInsertStatements.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                cmd.CommandText = referenceInsertStatements[i];
                cmd.Prepare();
                cmd.ExecuteNonQuery();
            }

            // Group by exact, file-scoped ID before pagination, preserving the full classification tuple of the winning link.
            cmd.CommandText = """
                WITH Grouped AS (
                    SELECT Direction, Id, IFNULL(group_concat(Relation, ', '), '') AS Relation
                    FROM temp.Links
                    GROUP BY Direction, Id
                ),
                Ranked AS (
                    SELECT Direction, Id, EvidenceKind, ResolutionStatus, IsResolved, Confidence,
                           ROW_NUMBER() OVER (PARTITION BY Direction, Id ORDER BY RankKey ASC, Relation ASC) AS rn
                    FROM temp.Links
                )
                INSERT INTO temp.Neighbors
                SELECT g.Direction, g.Id, IFNULL(a.Name,''), IFNULL(a.Type,0), IFNULL(a.PathID,0),
                       IFNULL(f.SerializedFileName,''), g.Relation,
                       r.EvidenceKind, r.ResolutionStatus, r.IsResolved, r.Confidence
                FROM Grouped g
                INNER JOIN Ranked r ON r.Direction = g.Direction AND r.Id = g.Id AND r.rn = 1
                LEFT JOIN Assets a ON a.ProjectId=$project AND a.UniqueID=g.Id
                LEFT JOIN SourceFiles f ON f.ProjectId=$project AND f.Id=a.SourceFileId;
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
