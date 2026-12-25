using PmxStudio.Core.Models;

namespace PmxStudio.Core.Indexing;

public static class PmxIndexRemapper
{
    public static int MapIndex(int oldIndex, int[] oldToNew)
    {
        if ((uint)oldIndex >= (uint)oldToNew.Length) return -1;
        return oldToNew[oldIndex];
    }

    public static void RemapVertices(PmxDocument doc, int[] oldToNewVertex)
    {
        // Rebuild surface indices per material so FaceVertexCount stays exact
        var newIndices = new List<int>(doc.Indices.Length);
        int offset = 0;
        foreach (var mat in doc.Materials)
        {
            int matStart = offset;
            int matEnd = Math.Min(doc.Indices.Length, offset + mat.FaceVertexCount);
            int keptCount = 0;

            for (int i = matStart; i + 2 < matEnd; i += 3)
            {
                int i0 = MapIndex(doc.Indices[i], oldToNewVertex);
                int i1 = MapIndex(doc.Indices[i + 1], oldToNewVertex);
                int i2 = MapIndex(doc.Indices[i + 2], oldToNewVertex);
                if (i0 >= 0 && i1 >= 0 && i2 >= 0 && i0 != i1 && i1 != i2 && i0 != i2)
                {
                    newIndices.Add(i0);
                    newIndices.Add(i1);
                    newIndices.Add(i2);
                    keptCount += 3;
                }
            }

            mat.FaceVertexCount = keptCount;
            offset += (matEnd - matStart);
        }

        doc.Indices = [.. newIndices];

        // Remap Vertex & UV Morph offsets
        foreach (var morph in doc.Morphs)
        {
            if (morph.Type == PmxMorphType.Vertex && morph.VertexOffsets.Count > 0)
            {
                var next = new List<PmxVertexMorphOffset>(morph.VertexOffsets.Count);
                foreach (var o in morph.VertexOffsets)
                {
                    int mapped = MapIndex(o.VertexIndex, oldToNewVertex);
                    if (mapped >= 0)
                        next.Add(new PmxVertexMorphOffset { VertexIndex = mapped, Offset = o.Offset });
                }
                morph.VertexOffsets = next;
            }
            else if (morph.Type is PmxMorphType.Uv or PmxMorphType.AdditionalUv1 or PmxMorphType.AdditionalUv2
                     or PmxMorphType.AdditionalUv3 or PmxMorphType.AdditionalUv4 && morph.UvOffsets.Count > 0)
            {
                var next = new List<PmxUvMorphOffset>(morph.UvOffsets.Count);
                foreach (var o in morph.UvOffsets)
                {
                    int mapped = MapIndex(o.VertexIndex, oldToNewVertex);
                    if (mapped >= 0)
                        next.Add(new PmxUvMorphOffset { VertexIndex = mapped, Offset = o.Offset });
                }
                morph.UvOffsets = next;
            }
        }

        // Remap SoftBody vertex references
        foreach (var sb in doc.SoftBodies)
        {
            var nextAnchors = new List<PmxSoftBodyAnchor>(sb.Anchors.Count);
            foreach (var a in sb.Anchors)
            {
                int mapped = MapIndex(a.VertexIndex, oldToNewVertex);
                if (mapped >= 0)
                    nextAnchors.Add(new PmxSoftBodyAnchor { RigidBodyIndex = a.RigidBodyIndex, VertexIndex = mapped, NearMode = a.NearMode });
            }
            sb.Anchors = nextAnchors;

            var nextPins = new List<int>(sb.PinVertexIndices.Count);
            foreach (int p in sb.PinVertexIndices)
            {
                int mapped = MapIndex(p, oldToNewVertex);
                if (mapped >= 0) nextPins.Add(mapped);
            }
            sb.PinVertexIndices = nextPins;
        }
    }

    public static void RemapBones(PmxDocument doc, int[] oldToNewBone)
    {
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            ref var v = ref doc.Vertices[i];
            if (v.Bone0 >= 0) v.Bone0 = MapIndex(v.Bone0, oldToNewBone);
            if (v.Bone1 >= 0) v.Bone1 = MapIndex(v.Bone1, oldToNewBone);
            if (v.Bone2 >= 0) v.Bone2 = MapIndex(v.Bone2, oldToNewBone);
            if (v.Bone3 >= 0) v.Bone3 = MapIndex(v.Bone3, oldToNewBone);
            if (v.Bone0 < 0 && doc.Bones.Count > 0)
            {
                v.Bone0 = 0;
                v.NormalizeWeights();
            }
        }

        foreach (var b in doc.Bones)
        {
            if (b.ParentBoneIndex >= 0)
                b.ParentBoneIndex = MapIndex(b.ParentBoneIndex, oldToNewBone);
            if ((b.Flags & PmxBoneFlags.ConnectionByBone) != 0 && b.TailBoneIndex >= 0)
                b.TailBoneIndex = MapIndex(b.TailBoneIndex, oldToNewBone);
            if ((b.Flags & (PmxBoneFlags.AppendRotation | PmxBoneFlags.AppendMove)) != 0 && b.AppendParentIndex >= 0)
                b.AppendParentIndex = MapIndex(b.AppendParentIndex, oldToNewBone);
            if ((b.Flags & PmxBoneFlags.Ik) != 0)
            {
                if (b.IkTargetBoneIndex >= 0)
                    b.IkTargetBoneIndex = MapIndex(b.IkTargetBoneIndex, oldToNewBone);
                b.IkLinks.RemoveAll(link =>
                {
                    link.BoneIndex = MapIndex(link.BoneIndex, oldToNewBone);
                    return link.BoneIndex < 0;
                });
            }
        }

        foreach (var morph in doc.Morphs)
        {
            if (morph.Type == PmxMorphType.Bone && morph.BoneOffsets.Count > 0)
            {
                var next = new List<PmxBoneMorphOffset>(morph.BoneOffsets.Count);
                foreach (var o in morph.BoneOffsets)
                {
                    int mapped = MapIndex(o.BoneIndex, oldToNewBone);
                    if (mapped >= 0)
                        next.Add(new PmxBoneMorphOffset { BoneIndex = mapped, Translation = o.Translation, Rotation = o.Rotation });
                }
                morph.BoneOffsets = next;
            }
        }

        foreach (var frame in doc.DisplayFrames)
        {
            var next = new List<PmxDisplayFrameElement>(frame.Elements.Count);
            foreach (var elem in frame.Elements)
            {
                if (!elem.IsMorph)
                {
                    int mapped = MapIndex(elem.Index, oldToNewBone);
                    if (mapped >= 0) next.Add(new PmxDisplayFrameElement { IsMorph = false, Index = mapped });
                }
                else
                {
                    next.Add(elem);
                }
            }
            frame.Elements = next;
        }

        foreach (var rb in doc.RigidBodies)
        {
            if (rb.BoneIndex >= 0)
                rb.BoneIndex = MapIndex(rb.BoneIndex, oldToNewBone);
        }
    }

    public static void RemapMaterials(PmxDocument doc, int[] oldToNewMat)
    {
        foreach (var morph in doc.Morphs)
        {
            if (morph.Type == PmxMorphType.Material && morph.MaterialOffsets.Count > 0)
            {
                var next = new List<PmxMaterialMorphOffset>(morph.MaterialOffsets.Count);
                foreach (var o in morph.MaterialOffsets)
                {
                    if (o.MaterialIndex < 0)
                    {
                        next.Add(o); // -1 means apply to ALL materials
                    }
                    else
                    {
                        int mapped = MapIndex(o.MaterialIndex, oldToNewMat);
                        if (mapped >= 0)
                        {
                            var copy = o;
                            copy.MaterialIndex = mapped;
                            next.Add(copy);
                        }
                    }
                }
                morph.MaterialOffsets = next;
            }
        }

        foreach (var sb in doc.SoftBodies)
        {
            if (sb.MaterialIndex >= 0)
                sb.MaterialIndex = MapIndex(sb.MaterialIndex, oldToNewMat);
        }
    }

    public static void RemapMorphs(PmxDocument doc, int[] oldToNewMorph)
    {
        foreach (var morph in doc.Morphs)
        {
            if (morph.Type is PmxMorphType.Group or PmxMorphType.Flip && morph.GroupOffsets.Count > 0)
            {
                var next = new List<PmxGroupMorphOffset>(morph.GroupOffsets.Count);
                foreach (var o in morph.GroupOffsets)
                {
                    int mapped = MapIndex(o.MorphIndex, oldToNewMorph);
                    if (mapped >= 0)
                        next.Add(new PmxGroupMorphOffset { MorphIndex = mapped, Weight = o.Weight });
                }
                morph.GroupOffsets = next;
            }
        }

        foreach (var frame in doc.DisplayFrames)
        {
            var next = new List<PmxDisplayFrameElement>(frame.Elements.Count);
            foreach (var elem in frame.Elements)
            {
                if (elem.IsMorph)
                {
                    int mapped = MapIndex(elem.Index, oldToNewMorph);
                    if (mapped >= 0) next.Add(new PmxDisplayFrameElement { IsMorph = true, Index = mapped });
                }
                else
                {
                    next.Add(elem);
                }
            }
            frame.Elements = next;
        }
    }

    public static void RemapRigidBodies(PmxDocument doc, int[] oldToNewRb)
    {
        foreach (var j in doc.Joints)
        {
            if (j.RigidBodyA >= 0) j.RigidBodyA = MapIndex(j.RigidBodyA, oldToNewRb);
            if (j.RigidBodyB >= 0) j.RigidBodyB = MapIndex(j.RigidBodyB, oldToNewRb);
        }

        foreach (var morph in doc.Morphs)
        {
            if (morph.Type == PmxMorphType.Impulse && morph.ImpulseOffsets.Count > 0)
            {
                var next = new List<PmxImpulseMorphOffset>(morph.ImpulseOffsets.Count);
                foreach (var o in morph.ImpulseOffsets)
                {
                    int mapped = MapIndex(o.RigidBodyIndex, oldToNewRb);
                    if (mapped >= 0)
                    {
                        var copy = o;
                        copy.RigidBodyIndex = mapped;
                        next.Add(copy);
                    }
                }
                morph.ImpulseOffsets = next;
            }
        }

        foreach (var sb in doc.SoftBodies)
        {
            var next = new List<PmxSoftBodyAnchor>(sb.Anchors.Count);
            foreach (var a in sb.Anchors)
            {
                int mapped = MapIndex(a.RigidBodyIndex, oldToNewRb);
                if (mapped >= 0)
                    next.Add(new PmxSoftBodyAnchor { RigidBodyIndex = mapped, VertexIndex = a.VertexIndex, NearMode = a.NearMode });
            }
            sb.Anchors = next;
        }
    }

    public static void RemapTextures(PmxDocument doc, int[] oldToNewTex)
    {
        foreach (var m in doc.Materials)
        {
            if (m.TextureIndex >= 0) m.TextureIndex = MapIndex(m.TextureIndex, oldToNewTex);
            if (m.SphereTextureIndex >= 0) m.SphereTextureIndex = MapIndex(m.SphereTextureIndex, oldToNewTex);
            if (!m.SharedToonFlag && m.ToonIndex >= 0) m.ToonIndex = MapIndex(m.ToonIndex, oldToNewTex);
        }
    }
}
