using PmxStudio.Core.Indexing;
using PmxStudio.Core.Models;

namespace PmxStudio.Core.Tools;

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error
}

public sealed record DiagnosticItem(
    string Code,
    DiagnosticSeverity Severity,
    string Category,
    string Title,
    string Detail,
    int TargetIndex = -1,
    bool CanAutoFix = false);

public static class ModelDiagnostics
{
    public static List<DiagnosticItem> Analyze(PmxDocument doc)
    {
        var items = new List<DiagnosticItem>();

        // 1. Face index & Material face count integrity
        int matFaceSum = 0;
        for (int i = 0; i < doc.Materials.Count; i++)
        {
            var m = doc.Materials[i];
            if (m.FaceVertexCount < 0 || m.FaceVertexCount % 3 != 0)
            {
                items.Add(new DiagnosticItem(
                    "MAT_FACE_INVALID", DiagnosticSeverity.Error, "材质",
                    $"材质 #{i} ({m.Name}) 面顶点数不是 3 的倍数",
                    $"FaceVertexCount = {m.FaceVertexCount}", i));
            }
            matFaceSum += m.FaceVertexCount;
        }

        if (matFaceSum != doc.Indices.Length)
        {
            items.Add(new DiagnosticItem(
                "FACE_COUNT_MISMATCH", DiagnosticSeverity.Error, "网格",
                "材质面总数与模型总索引数不一致",
                $"材质累计 {matFaceSum}，实际索引数组长度 {doc.Indices.Length}"));
        }

        int outOfRangeFaces = 0;
        var usedVertices = new bool[doc.Vertices.Length];
        for (int i = 0; i < doc.Indices.Length; i++)
        {
            int vi = doc.Indices[i];
            if ((uint)vi >= (uint)doc.Vertices.Length)
                outOfRangeFaces++;
            else
                usedVertices[vi] = true;
        }

        if (outOfRangeFaces > 0)
        {
            items.Add(new DiagnosticItem(
                "FACE_INDEX_OOR", DiagnosticSeverity.Error, "网格",
                $"存在 {outOfRangeFaces} 个越界面顶点索引",
                "越界顶点索引会导致 MMD 渲染错乱或直接闪退。"));
        }

        // 2. Orphan vertices
        int orphanCount = 0;
        for (int i = 0; i < usedVertices.Length; i++)
            if (!usedVertices[i]) orphanCount++;

        if (orphanCount > 0)
        {
            items.Add(new DiagnosticItem(
                "ORPHAN_VERTICES", DiagnosticSeverity.Warning, "网格",
                $"发现 {orphanCount} 个孤立顶点（未被任何三角面引用）",
                "孤立顶点常见于删除材质/拆件后残留，建议一键清理以减小模型体积。",
                -1, CanAutoFix: true));
        }

        // 3. Vertex weights & bone references
        int badWeightSum = 0;
        int badBoneRef = 0;
        int boneCount = doc.Bones.Count;
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            ref readonly var v = ref doc.Vertices[i];
            float sum = v.WeightSum;
            if (!float.IsFinite(sum) || MathF.Abs(sum - 1f) > 0.01f)
                badWeightSum++;

            int slots = v.WeightType switch
            {
                PmxWeightType.Bdef1 => 1,
                PmxWeightType.Bdef2 or PmxWeightType.Sdef => 2,
                _ => 4
            };
            bool bad = false;
            for (int s = 0; s < slots; s++)
            {
                int bi = v.GetBoneIndex(s);
                float w = v.GetBoneWeight(s);
                if (w > 1e-5f && (bi < 0 || bi >= boneCount))
                    bad = true;
            }
            if (bad) badBoneRef++;
        }

        if (badWeightSum > 0)
        {
            items.Add(new DiagnosticItem(
                "WEIGHT_NOT_NORMALIZED", DiagnosticSeverity.Warning, "权重",
                $"发现 {badWeightSum} 个顶点的骨骼权重总和偏离 1.0",
                "未归一化的权重在 MMD/动画变形时会导致网格缩放畸变。",
                -1, CanAutoFix: true));
        }

        if (badBoneRef > 0)
        {
            items.Add(new DiagnosticItem(
                "WEIGHT_INVALID_BONE", DiagnosticSeverity.Error, "权重",
                $"发现 {badBoneRef} 个顶点绑定了非法/越界骨骼索引",
                "可将失效骨骼槽重置为根骨骼并重新归一化权重。",
                -1, CanAutoFix: true));
        }

        // 4. Bone hierarchy cycles & invalid parent
        int invalidParent = 0;
        int cycleCount = 0;
        var visited = new int[boneCount]; // 0=unvisited, 1=visiting, 2=done
        for (int i = 0; i < boneCount; i++)
        {
            int p = doc.Bones[i].ParentBoneIndex;
            if (p >= boneCount || p == i)
            {
                invalidParent++;
                items.Add(new DiagnosticItem(
                    "BONE_BAD_PARENT", DiagnosticSeverity.Error, "骨骼",
                    $"骨骼 #{i} ({doc.Bones[i].Name}) 父骨骼索引非法 ({p})",
                    "父骨骼指向自身或越界索引。", i, CanAutoFix: true));
            }
        }

        for (int i = 0; i < boneCount; i++)
        {
            if (visited[i] != 0) continue;
            int cur = i;
            var stack = new List<int>();
            while (cur >= 0 && cur < boneCount)
            {
                if (visited[cur] == 2) break;
                if (visited[cur] == 1)
                {
                    cycleCount++;
                    items.Add(new DiagnosticItem(
                        "BONE_CYCLE", DiagnosticSeverity.Error, "骨骼",
                        $"检测到骨骼父子循环链（涉及骨骼 #{cur} {doc.Bones[cur].Name}）",
                        "父子循环会导致骨骼矩阵死循环或 MMD 崩坏。", cur, CanAutoFix: true));
                    break;
                }
                visited[cur] = 1;
                stack.Add(cur);
                cur = doc.Bones[cur].ParentBoneIndex;
            }
            foreach (int s in stack) visited[s] = 2;
        }

        // 5. Joints missing RigidBodyA or RigidBodyB (MMD Crash Red Card!)
        int rbCount = doc.RigidBodies.Count;
        for (int i = 0; i < doc.Joints.Count; i++)
        {
            var j = doc.Joints[i];
            if (j.RigidBodyA < 0 || j.RigidBodyA >= rbCount || j.RigidBodyB < 0 || j.RigidBodyB >= rbCount)
            {
                items.Add(new DiagnosticItem(
                    "JOINT_MISSING_RB", DiagnosticSeverity.Error, "Joint",
                    $"Joint #{i} ({j.Name}) 未连接两个有效刚体 (A={j.RigidBodyA}, B={j.RigidBodyB})",
                    "根据 MMD 规范，缺少刚体 A 或 B 的 6DoF Joint 导入 MMD 会直接崩溃！可一键清理无效 Joint。",
                    i, CanAutoFix: true));
            }
        }

        // 6. Textures missing or absolute path
        string baseDir = doc.BaseDirectory;
        for (int i = 0; i < doc.Textures.Count; i++)
        {
            string tex = doc.Textures[i];
            if (string.IsNullOrWhiteSpace(tex)) continue;
            if (Path.IsPathRooted(tex))
            {
                items.Add(new DiagnosticItem(
                    "TEX_ABSOLUTE_PATH", DiagnosticSeverity.Warning, "贴图",
                    $"贴图 #{i} 使用了绝对路径: {tex}",
                    "分享或移动模型目录后会导致贴图丢失，建议转为相对路径。", i, CanAutoFix: true));
            }
            if (!string.IsNullOrEmpty(baseDir))
            {
                string full = Path.IsPathRooted(tex) ? tex : Path.Combine(baseDir, tex);
                if (!File.Exists(full))
                {
                    items.Add(new DiagnosticItem(
                        "TEX_MISSING", DiagnosticSeverity.Warning, "贴图",
                        $"找不到贴图文件 #{i}: {tex}",
                        $"期望路径: {full}", i));
                }
            }
        }

        // 7. Display frames validation
        for (int i = 0; i < doc.DisplayFrames.Count; i++)
        {
            var df = doc.DisplayFrames[i];
            int badElems = 0;
            foreach (var el in df.Elements)
            {
                if (el.IsMorph && (el.Index < 0 || el.Index >= doc.Morphs.Count)) badElems++;
                if (!el.IsMorph && (el.Index < 0 || el.Index >= boneCount)) badElems++;
            }
            if (badElems > 0)
            {
                items.Add(new DiagnosticItem(
                    "FRAME_BAD_REF", DiagnosticSeverity.Warning, "显示框",
                    $"显示框 #{i} ({df.Name}) 包含 {badElems} 个失效引用",
                    "删除骨骼/表情后未同步清理显示框会导致 MMD 显示异常。", i, CanAutoFix: true));
            }
        }

        // 8. PMX 2.1 compatibility info
        if (doc.RequiresPmx21())
        {
            items.Add(new DiagnosticItem(
                "PMX21_FEATURES", DiagnosticSeverity.Info, "兼容性",
                "模型使用了 PMX 2.1 扩展特性（如 QDEF/脉冲表情/软体/扩展 Joint）",
                "保存时将自动使用 PMX 2.1 格式；经典 MMD 9.32 可能忽略或不支持部分 2.1 扩展。"));
        }

        return items;
    }

    public static int AutoFixAll(PmxDocument doc)
    {
        int fixCount = 0;

        // 1. Fix bone invalid parents & cycles
        int boneCount = doc.Bones.Count;
        for (int i = 0; i < boneCount; i++)
        {
            var b = doc.Bones[i];
            if (b.ParentBoneIndex >= boneCount || b.ParentBoneIndex == i)
            {
                b.ParentBoneIndex = -1;
                fixCount++;
            }
        }

        var visited = new int[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            if (visited[i] != 0) continue;
            int cur = i;
            var path = new List<int>();
            while (cur >= 0 && cur < boneCount)
            {
                if (visited[cur] == 2) break;
                if (visited[cur] == 1)
                {
                    doc.Bones[cur].ParentBoneIndex = -1;
                    fixCount++;
                    break;
                }
                visited[cur] = 1;
                path.Add(cur);
                cur = doc.Bones[cur].ParentBoneIndex;
            }
            foreach (int p in path) visited[p] = 2;
        }

        // 2. Fix invalid bone weights & normalize
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            ref var v = ref doc.Vertices[i];
            bool changed = false;
            int fallbackBone = boneCount > 0 ? 0 : -1;

            if (v.Bone0 >= boneCount || v.Bone0 < 0) { v.Bone0 = fallbackBone; changed = true; }
            if (v.Bone1 >= boneCount) { v.Bone1 = -1; v.Weight1 = 0f; changed = true; }
            if (v.Bone2 >= boneCount) { v.Bone2 = -1; v.Weight2 = 0f; changed = true; }
            if (v.Bone3 >= boneCount) { v.Bone3 = -1; v.Weight3 = 0f; changed = true; }

            float sum = v.WeightSum;
            if (changed || !float.IsFinite(sum) || MathF.Abs(sum - 1f) > 0.01f)
            {
                v.NormalizeWeights();
                fixCount++;
            }
        }

        // 3. Remove invalid joints
        int rbCount = doc.RigidBodies.Count;
        int removedJoints = doc.Joints.RemoveAll(j =>
            j.RigidBodyA < 0 || j.RigidBodyA >= rbCount ||
            j.RigidBodyB < 0 || j.RigidBodyB >= rbCount);
        fixCount += removedJoints;

        // 4. Clean invalid display frame refs
        foreach (var df in doc.DisplayFrames)
        {
            int removed = df.Elements.RemoveAll(el =>
                el.IsMorph ? (el.Index < 0 || el.Index >= doc.Morphs.Count)
                           : (el.Index < 0 || el.Index >= boneCount));
            fixCount += removed;
        }

        // 5. Normalize absolute texture paths when inside baseDir
        string baseDir = doc.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir))
        {
            for (int i = 0; i < doc.Textures.Count; i++)
            {
                string tex = doc.Textures[i];
                if (!string.IsNullOrWhiteSpace(tex) && Path.IsPathRooted(tex))
                {
                    try
                    {
                        string rel = Path.GetRelativePath(baseDir, tex);
                        if (!rel.StartsWith("..", StringComparison.Ordinal))
                        {
                            doc.Textures[i] = rel;
                            fixCount++;
                        }
                    }
                    catch { }
                }
            }
        }

        // 6. Clean orphan vertices
        int removedOrphans = RemoveOrphanVertices(doc);
        fixCount += removedOrphans;

        if (fixCount > 0) doc.IsDirty = true;
        return fixCount;
    }

    public static int RemoveOrphanVertices(PmxDocument doc)
    {
        if (doc.Vertices.Length == 0) return 0;

        var used = new bool[doc.Vertices.Length];
        for (int i = 0; i < doc.Indices.Length; i++)
        {
            int vi = doc.Indices[i];
            if ((uint)vi < (uint)used.Length)
                used[vi] = true;
        }

        int kept = 0;
        for (int i = 0; i < used.Length; i++)
            if (used[i]) kept++;

        int removed = doc.Vertices.Length - kept;
        if (removed == 0) return 0;

        var oldToNew = new int[doc.Vertices.Length];
        var newVertices = new PmxVertex[kept];
        int write = 0;
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            if (used[i])
            {
                oldToNew[i] = write;
                newVertices[write++] = doc.Vertices[i];
            }
            else
            {
                oldToNew[i] = -1;
            }
        }

        doc.Vertices = newVertices;
        PmxIndexRemapper.RemapVertices(doc, oldToNew);
        doc.IsDirty = true;
        return removed;
    }

    public static int RelinkTexturesFromFolder(PmxDocument doc, string searchFolder)
    {
        if (string.IsNullOrWhiteSpace(searchFolder) || !Directory.Exists(searchFolder))
            return 0;

        var fileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(searchFolder, "*.*", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            fileMap.TryAdd(name, file);
        }

        string baseDir = doc.BaseDirectory;
        int fixedCount = 0;
        for (int i = 0; i < doc.Textures.Count; i++)
        {
            string tex = doc.Textures[i];
            if (string.IsNullOrWhiteSpace(tex)) continue;
            string currentFull = Path.IsPathRooted(tex) ? tex : Path.Combine(baseDir, tex);
            if (!string.IsNullOrEmpty(baseDir) && File.Exists(currentFull)) continue;

            string fileName = Path.GetFileName(tex.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
            if (fileMap.TryGetValue(fileName, out string? found))
            {
                doc.Textures[i] = !string.IsNullOrEmpty(baseDir)
                    ? Path.GetRelativePath(baseDir, found)
                    : found;
                fixedCount++;
            }
        }

        if (fixedCount > 0) doc.IsDirty = true;
        return fixedCount;
    }
}
