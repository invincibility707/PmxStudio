using System.Numerics;
using PmxStudio.Core.Indexing;
using PmxStudio.Core.Models;

namespace PmxStudio.Core.Tools;

public static class ModelingOperations
{
    public static int DeleteMaterialsAndOrphans(PmxDocument doc, IReadOnlyCollection<int> materialIndices)
    {
        if (materialIndices.Count == 0 || doc.Materials.Count == 0) return 0;
        var toRemove = new HashSet<int>(materialIndices);

        var newIndices = new List<int>(doc.Indices.Length);
        var newMaterials = new List<PmxMaterial>(doc.Materials.Count);
        var oldToNewMat = new int[doc.Materials.Count];

        int offset = 0;
        int removedCount = 0;
        for (int i = 0; i < doc.Materials.Count; i++)
        {
            var mat = doc.Materials[i];
            int count = mat.FaceVertexCount;
            if (toRemove.Contains(i))
            {
                oldToNewMat[i] = -1;
                removedCount++;
            }
            else
            {
                oldToNewMat[i] = newMaterials.Count;
                newMaterials.Add(mat);
                int end = Math.Min(doc.Indices.Length, offset + count);
                for (int k = offset; k < end; k++)
                    newIndices.Add(doc.Indices[k]);
            }
            offset += count;
        }

        if (removedCount == 0) return 0;

        doc.Materials = newMaterials;
        doc.Indices = [.. newIndices];
        PmxIndexRemapper.RemapMaterials(doc, oldToNewMat);
        ModelDiagnostics.RemoveOrphanVertices(doc);
        doc.IsDirty = true;
        return removedCount;
    }

    public static int DeleteVertices(PmxDocument doc, IReadOnlyCollection<int> vertexIndices)
    {
        if (vertexIndices.Count == 0 || doc.Vertices.Length == 0) return 0;
        var removeSet = new HashSet<int>(vertexIndices);

        var oldToNew = new int[doc.Vertices.Length];
        var kept = new List<PmxVertex>(doc.Vertices.Length);
        int removed = 0;
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            if (removeSet.Contains(i))
            {
                oldToNew[i] = -1;
                removed++;
            }
            else
            {
                oldToNew[i] = kept.Count;
                kept.Add(doc.Vertices[i]);
            }
        }

        if (removed == 0) return 0;
        doc.Vertices = [.. kept];
        PmxIndexRemapper.RemapVertices(doc, oldToNew);
        doc.IsDirty = true;
        return removed;
    }

    public static int SplitSelectedToNewMaterial(PmxDocument doc, IReadOnlyCollection<int> selectedVertices, string newName = "分离材质")
    {
        if (selectedVertices.Count == 0 || doc.Indices.Length < 3) return -1;
        var sel = new HashSet<int>(selectedVertices);

        var splitIndices = new List<int>();
        var keptIndices = new List<int>(doc.Indices.Length);
        PmxMaterial? templateMat = null;

        int offset = 0;
        for (int m = 0; m < doc.Materials.Count; m++)
        {
            var mat = doc.Materials[m];
            int end = Math.Min(doc.Indices.Length, offset + mat.FaceVertexCount);
            int keptForMat = 0;
            for (int i = offset; i + 2 < end; i += 3)
            {
                int i0 = doc.Indices[i];
                int i1 = doc.Indices[i + 1];
                int i2 = doc.Indices[i + 2];
                if (sel.Contains(i0) && sel.Contains(i1) && sel.Contains(i2))
                {
                    splitIndices.Add(i0);
                    splitIndices.Add(i1);
                    splitIndices.Add(i2);
                    templateMat ??= mat;
                }
                else
                {
                    keptIndices.Add(i0);
                    keptIndices.Add(i1);
                    keptIndices.Add(i2);
                    keptForMat += 3;
                }
            }
            mat.FaceVertexCount = keptForMat;
            offset += (end - offset);
        }

        if (splitIndices.Count == 0) return -1;

        var newMat = templateMat != null ? templateMat.Clone() : new PmxMaterial();
        newMat.Name = newName;
        newMat.NameEnglish = "SplitMaterial";
        newMat.FaceVertexCount = splitIndices.Count;
        newMat.IsVisible = true;

        keptIndices.AddRange(splitIndices);
        doc.Indices = [.. keptIndices];
        doc.Materials.Add(newMat);
        doc.IsDirty = true;
        return doc.Materials.Count - 1;
    }

    public static bool MoveBone(PmxDocument doc, int fromIndex, int toIndex)
    {
        int count = doc.Bones.Count;
        if ((uint)fromIndex >= (uint)count || (uint)toIndex >= (uint)count || fromIndex == toIndex)
            return false;

        var bone = doc.Bones[fromIndex];
        doc.Bones.RemoveAt(fromIndex);
        doc.Bones.Insert(toIndex, bone);

        var oldToNew = new int[count];
        for (int i = 0; i < count; i++)
        {
            if (i == fromIndex) oldToNew[i] = toIndex;
            else if (fromIndex < toIndex && i > fromIndex && i <= toIndex) oldToNew[i] = i - 1;
            else if (fromIndex > toIndex && i >= toIndex && i < fromIndex) oldToNew[i] = i + 1;
            else oldToNew[i] = i;
        }

        PmxIndexRemapper.RemapBones(doc, oldToNew);
        doc.IsDirty = true;
        return true;
    }

    public static int DeleteBones(PmxDocument doc, IReadOnlyCollection<int> boneIndices)
    {
        if (boneIndices.Count == 0 || doc.Bones.Count == 0) return 0;
        var removeSet = new HashSet<int>(boneIndices);
        int oldCount = doc.Bones.Count;
        var oldToNew = new int[oldCount];
        var kept = new List<PmxBone>(oldCount);

        for (int i = 0; i < oldCount; i++)
        {
            if (removeSet.Contains(i))
            {
                oldToNew[i] = -1;
            }
            else
            {
                oldToNew[i] = kept.Count;
                kept.Add(doc.Bones[i]);
            }
        }

        int removed = oldCount - kept.Count;
        if (removed == 0) return 0;
        doc.Bones = kept;
        PmxIndexRemapper.RemapBones(doc, oldToNew);
        doc.IsDirty = true;
        return removed;
    }

    public static int DeleteRigidBodies(PmxDocument doc, IReadOnlyCollection<int> rbIndices)
    {
        if (rbIndices.Count == 0 || doc.RigidBodies.Count == 0) return 0;
        var removeSet = new HashSet<int>(rbIndices);
        int oldCount = doc.RigidBodies.Count;
        var oldToNew = new int[oldCount];
        var kept = new List<PmxRigidBody>(oldCount);

        for (int i = 0; i < oldCount; i++)
        {
            if (removeSet.Contains(i)) oldToNew[i] = -1;
            else
            {
                oldToNew[i] = kept.Count;
                kept.Add(doc.RigidBodies[i]);
            }
        }

        int removed = oldCount - kept.Count;
        if (removed == 0) return 0;
        doc.RigidBodies = kept;
        PmxIndexRemapper.RemapRigidBodies(doc, oldToNew);
        doc.IsDirty = true;
        return removed;
    }

    public static int DeleteJoints(PmxDocument doc, IReadOnlyCollection<int> jointIndices)
    {
        if (jointIndices.Count == 0) return 0;
        var set = new HashSet<int>(jointIndices);
        int removed = 0;
        for (int i = doc.Joints.Count - 1; i >= 0; i--)
        {
            if (set.Contains(i))
            {
                doc.Joints.RemoveAt(i);
                removed++;
            }
        }
        if (removed > 0) doc.IsDirty = true;
        return removed;
    }

    public static string MirrorSideName(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        if (name.Contains('左')) return name.Replace('左', '右');
        if (name.Contains('右')) return name.Replace('右', '左');
        if (name.EndsWith("_L", StringComparison.Ordinal)) return name[..^2] + "_R";
        if (name.EndsWith("_R", StringComparison.Ordinal)) return name[..^2] + "_L";
        if (name.EndsWith(".L", StringComparison.Ordinal)) return name[..^2] + ".R";
        if (name.EndsWith(".R", StringComparison.Ordinal)) return name[..^2] + ".L";
        if (name.EndsWith("_l", StringComparison.Ordinal)) return name[..^2] + "_r";
        if (name.EndsWith("_r", StringComparison.Ordinal)) return name[..^2] + "_l";
        if (name.StartsWith("L_", StringComparison.Ordinal)) return "R_" + name[2..];
        if (name.StartsWith("R_", StringComparison.Ordinal)) return "L_" + name[2..];
        return name + "_Mirror";
    }

    public static List<int> MirrorBonesX(PmxDocument doc, IReadOnlyCollection<int> sourceBoneIndices)
    {
        var created = new List<int>();
        var srcToNew = new Dictionary<int, int>();

        foreach (int idx in sourceBoneIndices.OrderBy(x => x))
        {
            if ((uint)idx >= (uint)doc.Bones.Count) continue;
            var src = doc.Bones[idx];
            var copy = src.Clone();
            copy.Name = MirrorSideName(src.Name);
            copy.NameEnglish = MirrorSideName(src.NameEnglish);
            copy.Position = new Vector3(-src.Position.X, src.Position.Y, src.Position.Z);
            copy.TailPositionOffset = new Vector3(-src.TailPositionOffset.X, src.TailPositionOffset.Y, src.TailPositionOffset.Z);
            copy.FixedAxis = new Vector3(-src.FixedAxis.X, src.FixedAxis.Y, src.FixedAxis.Z);
            copy.LocalAxisX = new Vector3(-src.LocalAxisX.X, src.LocalAxisX.Y, src.LocalAxisX.Z);
            copy.LocalAxisZ = new Vector3(-src.LocalAxisZ.X, src.LocalAxisZ.Y, src.LocalAxisZ.Z);

            int newIdx = doc.Bones.Count;
            doc.Bones.Add(copy);
            srcToNew[idx] = newIdx;
            created.Add(newIdx);
        }

        // Reconnect parent / tail / append / IK references inside the mirrored group
        foreach (int newIdx in created)
        {
            var b = doc.Bones[newIdx];
            if (srcToNew.TryGetValue(b.ParentBoneIndex, out int mp)) b.ParentBoneIndex = mp;
            if (srcToNew.TryGetValue(b.TailBoneIndex, out int mt)) b.TailBoneIndex = mt;
            if (srcToNew.TryGetValue(b.AppendParentIndex, out int ma)) b.AppendParentIndex = ma;
            if (srcToNew.TryGetValue(b.IkTargetBoneIndex, out int mi)) b.IkTargetBoneIndex = mi;
            foreach (var link in b.IkLinks)
            {
                if (srcToNew.TryGetValue(link.BoneIndex, out int ml)) link.BoneIndex = ml;
            }
        }

        if (created.Count > 0) doc.IsDirty = true;
        return created;
    }

    public static List<int> MirrorRigidBodiesAndJointsX(
        PmxDocument doc,
        IReadOnlyCollection<int> sourceRbIndices,
        IReadOnlyCollection<int>? sourceJointIndices = null)
    {
        var rbMap = new Dictionary<int, int>();
        var createdRbs = new List<int>();
        var boneNameMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < doc.Bones.Count; i++)
            boneNameMap.TryAdd(doc.Bones[i].Name, i);

        foreach (int idx in sourceRbIndices.OrderBy(x => x))
        {
            if ((uint)idx >= (uint)doc.RigidBodies.Count) continue;
            var src = doc.RigidBodies[idx];
            var copy = src.Clone();
            copy.Name = MirrorSideName(src.Name);
            copy.NameEnglish = MirrorSideName(src.NameEnglish);
            copy.Position = new Vector3(-src.Position.X, src.Position.Y, src.Position.Z);
            copy.Rotation = new Vector3(src.Rotation.X, -src.Rotation.Y, -src.Rotation.Z);

            if ((uint)src.BoneIndex < (uint)doc.Bones.Count)
            {
                string mirroredBoneName = MirrorSideName(doc.Bones[src.BoneIndex].Name);
                if (boneNameMap.TryGetValue(mirroredBoneName, out int mb))
                    copy.BoneIndex = mb;
            }

            int newIdx = doc.RigidBodies.Count;
            doc.RigidBodies.Add(copy);
            rbMap[idx] = newIdx;
            createdRbs.Add(newIdx);
        }

        IEnumerable<int> jointsToMirror = sourceJointIndices ??
            Enumerable.Range(0, doc.Joints.Count)
                .Where(ji => rbMap.ContainsKey(doc.Joints[ji].RigidBodyA) || rbMap.ContainsKey(doc.Joints[ji].RigidBodyB));

        foreach (int ji in jointsToMirror.ToList())
        {
            if ((uint)ji >= (uint)doc.Joints.Count) continue;
            var src = doc.Joints[ji];
            var copy = src.Clone();
            copy.Name = MirrorSideName(src.Name);
            copy.NameEnglish = MirrorSideName(src.NameEnglish);
            copy.Position = new Vector3(-src.Position.X, src.Position.Y, src.Position.Z);
            copy.Rotation = new Vector3(src.Rotation.X, -src.Rotation.Y, -src.Rotation.Z);
            if (rbMap.TryGetValue(src.RigidBodyA, out int ma)) copy.RigidBodyA = ma;
            if (rbMap.TryGetValue(src.RigidBodyB, out int mb)) copy.RigidBodyB = mb;
            copy.LinearLowerLimit = new Vector3(-src.LinearUpperLimit.X, src.LinearLowerLimit.Y, src.LinearLowerLimit.Z);
            copy.LinearUpperLimit = new Vector3(-src.LinearLowerLimit.X, src.LinearUpperLimit.Y, src.LinearUpperLimit.Z);
            copy.AngularLowerLimit = new Vector3(src.AngularLowerLimit.X, -src.AngularUpperLimit.Y, -src.AngularUpperLimit.Z);
            copy.AngularUpperLimit = new Vector3(src.AngularUpperLimit.X, -src.AngularLowerLimit.Y, -src.AngularLowerLimit.Z);
            doc.Joints.Add(copy);
        }

        if (createdRbs.Count > 0) doc.IsDirty = true;
        return createdRbs;
    }

    public static void AverageSelectedNormals(PmxDocument doc, IReadOnlyCollection<int> vertexIndices)
    {
        if (vertexIndices.Count == 0) return;
        Vector3 avg = Vector3.Zero;
        foreach (int idx in vertexIndices)
        {
            if ((uint)idx < (uint)doc.Vertices.Length)
                avg += doc.Vertices[idx].Normal;
        }
        if (avg.LengthSquared() < 1e-8f) return;
        avg = Vector3.Normalize(avg);
        foreach (int idx in vertexIndices)
        {
            if ((uint)idx < (uint)doc.Vertices.Length)
                doc.Vertices[idx].Normal = avg;
        }
        doc.IsDirty = true;
    }

    public static int CreateBoneAtSelectionCenter(PmxDocument doc, IReadOnlyCollection<int> vertexIndices, string boneName = "新骨骼")
    {
        Vector3 center = Vector3.Zero;
        int count = 0;
        foreach (int idx in vertexIndices)
        {
            if ((uint)idx < (uint)doc.Vertices.Length)
            {
                center += doc.Vertices[idx].Position;
                count++;
            }
        }
        if (count > 0) center /= count;

        int newBoneIndex = doc.Bones.Count;
        doc.Bones.Add(new PmxBone
        {
            Name = boneName,
            NameEnglish = "NewBone",
            Position = center,
            ParentBoneIndex = doc.Bones.Count > 0 ? 0 : -1,
            TailPositionOffset = new Vector3(0, 1.5f, 0),
            Flags = PmxBoneFlags.Rotatable | PmxBoneFlags.Movable | PmxBoneFlags.Visible | PmxBoneFlags.Controllable
        });

        foreach (int idx in vertexIndices)
        {
            if ((uint)idx < (uint)doc.Vertices.Length)
            {
                ref var v = ref doc.Vertices[idx];
                v.WeightType = PmxWeightType.Bdef1;
                v.Bone0 = newBoneIndex;
                v.Weight0 = 1f;
                v.Bone1 = v.Bone2 = v.Bone3 = -1;
                v.Weight1 = v.Weight2 = v.Weight3 = 0f;
            }
        }

        doc.IsDirty = true;
        return newBoneIndex;
    }

    public static void AutoWeightByBoneAxis(PmxDocument doc, IReadOnlyCollection<int> vertexIndices)
    {
        if (vertexIndices.Count == 0 || doc.Bones.Count == 0) return;

        // Build bone segments (start -> tail)
        var segments = new (int BoneIdx, Vector3 A, Vector3 B)[doc.Bones.Count];
        for (int i = 0; i < doc.Bones.Count; i++)
        {
            var b = doc.Bones[i];
            Vector3 a = b.Position;
            Vector3 tail = a;
            if ((b.Flags & PmxBoneFlags.ConnectionByBone) != 0 && (uint)b.TailBoneIndex < (uint)doc.Bones.Count)
                tail = doc.Bones[b.TailBoneIndex].Position;
            else
                tail = a + b.TailPositionOffset;
            segments[i] = (i, a, tail);
        }

        foreach (int vi in vertexIndices)
        {
            if ((uint)vi >= (uint)doc.Vertices.Length) continue;
            Vector3 p = doc.Vertices[vi].Position;

            int best0 = 0, best1 = -1;
            float dist0 = float.MaxValue, dist1 = float.MaxValue;

            for (int i = 0; i < segments.Length; i++)
            {
                float d = DistancePointToSegment(p, segments[i].A, segments[i].B);
                if (d < dist0)
                {
                    dist1 = dist0; best1 = best0;
                    dist0 = d; best0 = i;
                }
                else if (d < dist1)
                {
                    dist1 = d; best1 = i;
                }
            }

            ref var v = ref doc.Vertices[vi];
            if (best1 >= 0 && dist0 > 1e-4f && dist1 < dist0 * 2.5f)
            {
                float inv0 = 1f / (dist0 + 1e-4f);
                float inv1 = 1f / (dist1 + 1e-4f);
                v.WeightType = PmxWeightType.Bdef2;
                v.Bone0 = best0;
                v.Bone1 = best1;
                v.Weight0 = inv0 / (inv0 + inv1);
                v.Weight1 = 1f - v.Weight0;
                v.Bone2 = v.Bone3 = -1;
                v.Weight2 = v.Weight3 = 0f;
            }
            else
            {
                v.WeightType = PmxWeightType.Bdef1;
                v.Bone0 = best0;
                v.Weight0 = 1f;
                v.Bone1 = v.Bone2 = v.Bone3 = -1;
                v.Weight1 = v.Weight2 = v.Weight3 = 0f;
            }
        }

        doc.IsDirty = true;
    }

    public static int TransferWeights(
        PmxDocument targetDoc,
        IReadOnlyCollection<int> targetVertices,
        PmxDocument sourceDoc,
        IReadOnlyCollection<int> sourceVertices,
        int kNearest = 4)
    {
        if (targetVertices.Count == 0 || sourceVertices.Count == 0) return 0;

        // Map source bone index -> target bone index by name (or identity if same doc)
        int[] boneMap = new int[sourceDoc.Bones.Count];
        if (ReferenceEquals(sourceDoc, targetDoc))
        {
            for (int i = 0; i < boneMap.Length; i++) boneMap[i] = i;
        }
        else
        {
            var targetBonesByName = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < targetDoc.Bones.Count; i++)
                targetBonesByName.TryAdd(targetDoc.Bones[i].Name, i);
            for (int i = 0; i < sourceDoc.Bones.Count; i++)
                boneMap[i] = targetBonesByName.TryGetValue(sourceDoc.Bones[i].Name, out int tb) ? tb : -1;
        }

        var srcList = sourceVertices.Where(i => (uint)i < (uint)sourceDoc.Vertices.Length).ToArray();
        if (srcList.Length == 0) return 0;

        // Spatial hash acceleration for large meshes
        var bounds = sourceDoc.ComputeBounds();
        float cellSize = MathF.Max(0.25f, bounds.Radius / 24f);
        float invCell = 1f / cellSize;
        var grid = new Dictionary<(int, int, int), List<int>>();
        foreach (int si in srcList)
        {
            var p = sourceDoc.Vertices[si].Position;
            var key = ((int)MathF.Floor(p.X * invCell), (int)MathF.Floor(p.Y * invCell), (int)MathF.Floor(p.Z * invCell));
            if (!grid.TryGetValue(key, out var bucket))
            {
                bucket = [];
                grid[key] = bucket;
            }
            bucket.Add(si);
        }

        int k = Math.Clamp(kNearest, 1, 8);
        int updated = 0;
        var accum = new Dictionary<int, float>(8);
        var nearestIdx = new int[k];
        var nearestDistSq = new float[k];

        foreach (int ti in targetVertices)
        {
            if ((uint)ti >= (uint)targetDoc.Vertices.Length) continue;
            Vector3 tp = targetDoc.Vertices[ti].Position;

            Array.Fill(nearestIdx, -1);
            Array.Fill(nearestDistSq, float.MaxValue);

            var cKey = ((int)MathF.Floor(tp.X * invCell), (int)MathF.Floor(tp.Y * invCell), (int)MathF.Floor(tp.Z * invCell));
            int foundCount = 0;

            for (int radius = 0; radius <= 3 && foundCount < k; radius++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                for (int dy = -radius; dy <= radius; dy++)
                for (int dz = -radius; dz <= radius; dz++)
                {
                    if (radius > 0 && Math.Abs(dx) < radius && Math.Abs(dy) < radius && Math.Abs(dz) < radius)
                        continue;
                    if (!grid.TryGetValue((cKey.Item1 + dx, cKey.Item2 + dy, cKey.Item3 + dz), out var bucket))
                        continue;
                    foreach (int si in bucket)
                    {
                        float d2 = Vector3.DistanceSquared(tp, sourceDoc.Vertices[si].Position);
                        if (d2 < nearestDistSq[k - 1])
                        {
                            InsertNearest(nearestIdx, nearestDistSq, si, d2);
                            foundCount++;
                        }
                    }
                }
            }

            // Fallback linear scan if sparse
            if (nearestIdx[0] < 0)
            {
                foreach (int si in srcList)
                {
                    float d2 = Vector3.DistanceSquared(tp, sourceDoc.Vertices[si].Position);
                    if (d2 < nearestDistSq[k - 1])
                        InsertNearest(nearestIdx, nearestDistSq, si, d2);
                }
            }

            accum.Clear();
            for (int n = 0; n < k; n++)
            {
                int si = nearestIdx[n];
                if (si < 0) break;
                float invD = 1f / (MathF.Sqrt(nearestDistSq[n]) + 1e-5f);
                ref readonly var sv = ref sourceDoc.Vertices[si];
                int slots = sv.WeightType switch
                {
                    PmxWeightType.Bdef1 => 1,
                    PmxWeightType.Bdef2 or PmxWeightType.Sdef => 2,
                    _ => 4
                };
                for (int s = 0; s < slots; s++)
                {
                    int sb = sv.GetBoneIndex(s);
                    float sw = sv.GetBoneWeight(s);
                    if ((uint)sb < (uint)boneMap.Length && sw > 1e-6f)
                    {
                        int mappedBone = boneMap[sb];
                        if (mappedBone >= 0)
                            accum[mappedBone] = accum.GetValueOrDefault(mappedBone) + sw * invD;
                    }
                }
            }

            if (accum.Count == 0) continue;

            var top4 = accum.OrderByDescending(kv => kv.Value).Take(4).ToArray();
            ref var tv = ref targetDoc.Vertices[ti];
            tv.Bone0 = tv.Bone1 = tv.Bone2 = tv.Bone3 = -1;
            tv.Weight0 = tv.Weight1 = tv.Weight2 = tv.Weight3 = 0f;

            if (top4.Length == 1)
            {
                tv.WeightType = PmxWeightType.Bdef1;
                tv.Bone0 = top4[0].Key;
                tv.Weight0 = 1f;
            }
            else if (top4.Length == 2)
            {
                tv.WeightType = PmxWeightType.Bdef2;
                float sum = top4[0].Value + top4[1].Value;
                tv.Bone0 = top4[0].Key; tv.Weight0 = top4[0].Value / sum;
                tv.Bone1 = top4[1].Key; tv.Weight1 = 1f - tv.Weight0;
            }
            else
            {
                tv.WeightType = PmxWeightType.Bdef4;
                float sum = top4.Sum(x => x.Value);
                for (int s = 0; s < top4.Length; s++)
                    tv.SetBoneSlot(s, top4[s].Key, top4[s].Value / sum);
            }

            updated++;
        }

        if (updated > 0) targetDoc.IsDirty = true;
        return updated;
    }

    public static HashSet<int> ExpandSelectionToConnectedVertices(PmxDocument doc, IReadOnlyCollection<int> seedVertices)
    {
        var result = new HashSet<int>(seedVertices);
        if (result.Count == 0 || doc.Indices.Length < 3) return result;

        var adj = new Dictionary<int, List<int>>();
        for (int i = 0; i + 2 < doc.Indices.Length; i += 3)
        {
            int a = doc.Indices[i];
            int b = doc.Indices[i + 1];
            int c = doc.Indices[i + 2];
            AddEdge(adj, a, b); AddEdge(adj, b, a);
            AddEdge(adj, b, c); AddEdge(adj, c, b);
            AddEdge(adj, c, a); AddEdge(adj, a, c);
        }

        var queue = new Queue<int>(result);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (!adj.TryGetValue(cur, out var neighbors)) continue;
            foreach (int nb in neighbors)
            {
                if (result.Add(nb))
                    queue.Enqueue(nb);
            }
        }

        return result;
    }

    public static int BatchRename(IList<string> names, IReadOnlyCollection<int> indices, string prefix, string suffix, string find, string replace)
    {
        int count = 0;
        foreach (int i in indices)
        {
            if ((uint)i >= (uint)names.Count) continue;
            string cur = names[i];
            if (!string.IsNullOrEmpty(find))
                cur = cur.Replace(find, replace ?? string.Empty, StringComparison.Ordinal);
            names[i] = $"{prefix}{cur}{suffix}";
            count++;
        }
        return count;
    }

    private static void AddEdge(Dictionary<int, List<int>> adj, int from, int to)
    {
        if (!adj.TryGetValue(from, out var list))
        {
            list = new List<int>(6);
            adj[from] = list;
        }
        list.Add(to);
    }

    private static void InsertNearest(int[] idxArr, float[] distArr, int idx, float distSq)
    {
        int pos = idxArr.Length - 1;
        while (pos > 0 && distSq < distArr[pos - 1])
        {
            idxArr[pos] = idxArr[pos - 1];
            distArr[pos] = distArr[pos - 1];
            pos--;
        }
        idxArr[pos] = idx;
        distArr[pos] = distSq;
    }

    private static float DistancePointToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        Vector3 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-8f) return Vector3.Distance(p, a);
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector3.Distance(p, a + ab * t);
    }
}
