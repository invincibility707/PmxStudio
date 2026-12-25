using System.Numerics;
using System.Text;
using PmxStudio.Core.Models;

namespace PmxStudio.Core.IO;

public static class PmxWriter
{
    public static void WriteFileAtomic(PmxDocument doc, string path, bool? forcePmx21 = null)
    {
        string fullPath = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);

        string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                WriteStream(doc, fs, forcePmx21);
                fs.Flush(true);
            }

            if (File.Exists(fullPath))
                File.Replace(tempPath, fullPath, null);
            else
                File.Move(tempPath, fullPath);

            doc.FilePath = fullPath;
            doc.IsDirty = false;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public static byte[] WriteBytes(PmxDocument doc, bool? forcePmx21 = null)
    {
        using var ms = new MemoryStream(Math.Max(4096, doc.Vertices.Length * 48));
        WriteStream(doc, ms, forcePmx21);
        return ms.ToArray();
    }

    public static void WriteStream(PmxDocument doc, Stream stream, bool? forcePmx21 = null)
    {
        bool use21 = forcePmx21 ?? (doc.Header.Version >= 2.09f || doc.RequiresPmx21());
        float version = use21 ? 2.1f : 2.0f;

        // Auto-widen index sizes cleanly so edits never overflow
        byte vtxIdxSize = ComputeVertexIndexSize(doc.Vertices.Length);
        byte texIdxSize = ComputeSignedIndexSize(doc.Textures.Count);
        byte matIdxSize = ComputeSignedIndexSize(doc.Materials.Count);
        byte boneIdxSize = ComputeSignedIndexSize(doc.Bones.Count);
        byte morphIdxSize = ComputeSignedIndexSize(doc.Morphs.Count);
        byte rbIdxSize = ComputeSignedIndexSize(doc.RigidBodies.Count);

        doc.Header.Version = version;
        doc.Header.VertexIndexSize = vtxIdxSize;
        doc.Header.TextureIndexSize = texIdxSize;
        doc.Header.MaterialIndexSize = matIdxSize;
        doc.Header.BoneIndexSize = boneIdxSize;
        doc.Header.MorphIndexSize = morphIdxSize;
        doc.Header.RigidBodyIndexSize = rbIdxSize;

        Encoding textEncoding = doc.Header.Encoding == PmxTextEncoding.Utf8 ? Encoding.UTF8 : Encoding.Unicode;
        byte addUvCount = Math.Clamp(doc.Header.AdditionalVec4Count, (byte)0, (byte)4);

        using var bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

        // Signature & Header
        bw.Write((byte)'P');
        bw.Write((byte)'M');
        bw.Write((byte)'X');
        bw.Write((byte)' ');
        bw.Write(version);
        bw.Write((byte)8);
        bw.Write((byte)doc.Header.Encoding);
        bw.Write(addUvCount);
        bw.Write(vtxIdxSize);
        bw.Write(texIdxSize);
        bw.Write(matIdxSize);
        bw.Write(boneIdxSize);
        bw.Write(morphIdxSize);
        bw.Write(rbIdxSize);

        // Model Info
        WriteText(bw, doc.Info.Name, textEncoding);
        WriteText(bw, doc.Info.NameEnglish, textEncoding);
        WriteText(bw, doc.Info.Comment, textEncoding);
        WriteText(bw, doc.Info.CommentEnglish, textEncoding);

        // 1. Vertices
        bw.Write(doc.Vertices.Length);
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            ref readonly PmxVertex v = ref doc.Vertices[i];
            WriteVector3(bw, v.Position);
            WriteVector3(bw, v.Normal);
            WriteVector2(bw, v.Uv);

            if (addUvCount >= 1) WriteVector4(bw, v.AddUv0);
            if (addUvCount >= 2) WriteVector4(bw, v.AddUv1);
            if (addUvCount >= 3) WriteVector4(bw, v.AddUv2);
            if (addUvCount >= 4) WriteVector4(bw, v.AddUv3);

            bw.Write((byte)v.WeightType);
            switch (v.WeightType)
            {
                case PmxWeightType.Bdef1:
                    WriteSignedIndex(bw, v.Bone0, boneIdxSize);
                    break;
                case PmxWeightType.Bdef2:
                    WriteSignedIndex(bw, v.Bone0, boneIdxSize);
                    WriteSignedIndex(bw, v.Bone1, boneIdxSize);
                    bw.Write(v.Weight0);
                    break;
                case PmxWeightType.Bdef4:
                case PmxWeightType.Qdef:
                    WriteSignedIndex(bw, v.Bone0, boneIdxSize);
                    WriteSignedIndex(bw, v.Bone1, boneIdxSize);
                    WriteSignedIndex(bw, v.Bone2, boneIdxSize);
                    WriteSignedIndex(bw, v.Bone3, boneIdxSize);
                    bw.Write(v.Weight0);
                    bw.Write(v.Weight1);
                    bw.Write(v.Weight2);
                    bw.Write(v.Weight3);
                    break;
                case PmxWeightType.Sdef:
                    WriteSignedIndex(bw, v.Bone0, boneIdxSize);
                    WriteSignedIndex(bw, v.Bone1, boneIdxSize);
                    bw.Write(v.Weight0);
                    WriteVector3(bw, v.SdefC);
                    WriteVector3(bw, v.SdefR0);
                    WriteVector3(bw, v.SdefR1);
                    break;
            }

            bw.Write(v.EdgeScale);
        }

        // 2. Surfaces
        bw.Write(doc.Indices.Length);
        for (int i = 0; i < doc.Indices.Length; i++)
            WriteVertexIndex(bw, doc.Indices[i], vtxIdxSize);

        // 3. Textures
        bw.Write(doc.Textures.Count);
        foreach (string tex in doc.Textures)
            WriteText(bw, tex, textEncoding);

        // 4. Materials
        bw.Write(doc.Materials.Count);
        foreach (var m in doc.Materials)
        {
            WriteText(bw, m.Name, textEncoding);
            WriteText(bw, m.NameEnglish, textEncoding);
            WriteVector4(bw, m.Diffuse);
            WriteVector3(bw, m.Specular);
            bw.Write(m.SpecularPower);
            WriteVector3(bw, m.Ambient);
            bw.Write((byte)m.DrawFlags);
            WriteVector4(bw, m.EdgeColor);
            bw.Write(m.EdgeSize);
            WriteSignedIndex(bw, m.TextureIndex, texIdxSize);
            WriteSignedIndex(bw, m.SphereTextureIndex, texIdxSize);
            bw.Write((byte)m.SphereMode);
            bw.Write((byte)(m.SharedToonFlag ? 1 : 0));
            if (m.SharedToonFlag)
                bw.Write((byte)Math.Clamp(m.ToonIndex, 0, 9));
            else
                WriteSignedIndex(bw, m.ToonIndex, texIdxSize);
            WriteText(bw, m.Memo, textEncoding);
            bw.Write(m.FaceVertexCount);
        }

        // 5. Bones
        bw.Write(doc.Bones.Count);
        foreach (var b in doc.Bones)
        {
            WriteText(bw, b.Name, textEncoding);
            WriteText(bw, b.NameEnglish, textEncoding);
            WriteVector3(bw, b.Position);
            WriteSignedIndex(bw, b.ParentBoneIndex, boneIdxSize);
            bw.Write(b.DeformHierarchy);
            bw.Write((ushort)b.Flags);

            if ((b.Flags & PmxBoneFlags.ConnectionByBone) != 0)
                WriteSignedIndex(bw, b.TailBoneIndex, boneIdxSize);
            else
                WriteVector3(bw, b.TailPositionOffset);

            if ((b.Flags & (PmxBoneFlags.AppendRotation | PmxBoneFlags.AppendMove)) != 0)
            {
                WriteSignedIndex(bw, b.AppendParentIndex, boneIdxSize);
                bw.Write(b.AppendRatio);
            }

            if ((b.Flags & PmxBoneFlags.FixedAxis) != 0)
                WriteVector3(bw, b.FixedAxis);

            if ((b.Flags & PmxBoneFlags.LocalAxis) != 0)
            {
                WriteVector3(bw, b.LocalAxisX);
                WriteVector3(bw, b.LocalAxisZ);
            }

            if ((b.Flags & PmxBoneFlags.ExternalParent) != 0)
                bw.Write(b.ExternalParentKey);

            if ((b.Flags & PmxBoneFlags.Ik) != 0)
            {
                WriteSignedIndex(bw, b.IkTargetBoneIndex, boneIdxSize);
                bw.Write(b.IkLoopCount);
                bw.Write(b.IkLimitAngle);
                bw.Write(b.IkLinks.Count);
                foreach (var link in b.IkLinks)
                {
                    WriteSignedIndex(bw, link.BoneIndex, boneIdxSize);
                    bw.Write((byte)(link.HasAngleLimit ? 1 : 0));
                    if (link.HasAngleLimit)
                    {
                        WriteVector3(bw, link.LowerLimit);
                        WriteVector3(bw, link.UpperLimit);
                    }
                }
            }
        }

        // 6. Morphs
        bw.Write(doc.Morphs.Count);
        foreach (var morph in doc.Morphs)
        {
            WriteText(bw, morph.Name, textEncoding);
            WriteText(bw, morph.NameEnglish, textEncoding);
            bw.Write((byte)morph.Panel);
            bw.Write((byte)morph.Type);

            switch (morph.Type)
            {
                case PmxMorphType.Group:
                case PmxMorphType.Flip:
                    bw.Write(morph.GroupOffsets.Count);
                    foreach (var o in morph.GroupOffsets)
                    {
                        WriteSignedIndex(bw, o.MorphIndex, morphIdxSize);
                        bw.Write(o.Weight);
                    }
                    break;
                case PmxMorphType.Vertex:
                    bw.Write(morph.VertexOffsets.Count);
                    foreach (var o in morph.VertexOffsets)
                    {
                        WriteVertexIndex(bw, o.VertexIndex, vtxIdxSize);
                        WriteVector3(bw, o.Offset);
                    }
                    break;
                case PmxMorphType.Bone:
                    bw.Write(morph.BoneOffsets.Count);
                    foreach (var o in morph.BoneOffsets)
                    {
                        WriteSignedIndex(bw, o.BoneIndex, boneIdxSize);
                        WriteVector3(bw, o.Translation);
                        WriteQuaternion(bw, o.Rotation);
                    }
                    break;
                case PmxMorphType.Uv:
                case PmxMorphType.AdditionalUv1:
                case PmxMorphType.AdditionalUv2:
                case PmxMorphType.AdditionalUv3:
                case PmxMorphType.AdditionalUv4:
                    bw.Write(morph.UvOffsets.Count);
                    foreach (var o in morph.UvOffsets)
                    {
                        WriteVertexIndex(bw, o.VertexIndex, vtxIdxSize);
                        WriteVector4(bw, o.Offset);
                    }
                    break;
                case PmxMorphType.Material:
                    bw.Write(morph.MaterialOffsets.Count);
                    foreach (var o in morph.MaterialOffsets)
                    {
                        WriteSignedIndex(bw, o.MaterialIndex, matIdxSize);
                        bw.Write(o.Operation);
                        WriteVector4(bw, o.Diffuse);
                        WriteVector3(bw, o.Specular);
                        bw.Write(o.SpecularPower);
                        WriteVector3(bw, o.Ambient);
                        WriteVector4(bw, o.EdgeColor);
                        bw.Write(o.EdgeSize);
                        WriteVector4(bw, o.TextureTint);
                        WriteVector4(bw, o.SphereTint);
                        WriteVector4(bw, o.ToonTint);
                    }
                    break;
                case PmxMorphType.Impulse:
                    bw.Write(morph.ImpulseOffsets.Count);
                    foreach (var o in morph.ImpulseOffsets)
                    {
                        WriteSignedIndex(bw, o.RigidBodyIndex, rbIdxSize);
                        bw.Write(o.IsLocal);
                        WriteVector3(bw, o.Velocity);
                        WriteVector3(bw, o.Torque);
                    }
                    break;
            }
        }

        // 7. Display Frames
        bw.Write(doc.DisplayFrames.Count);
        foreach (var frame in doc.DisplayFrames)
        {
            WriteText(bw, frame.Name, textEncoding);
            WriteText(bw, frame.NameEnglish, textEncoding);
            bw.Write((byte)(frame.IsSpecial ? 1 : 0));
            bw.Write(frame.Elements.Count);
            foreach (var elem in frame.Elements)
            {
                bw.Write((byte)(elem.IsMorph ? 1 : 0));
                WriteSignedIndex(bw, elem.Index, elem.IsMorph ? morphIdxSize : boneIdxSize);
            }
        }

        // 8. Rigid Bodies
        bw.Write(doc.RigidBodies.Count);
        foreach (var rb in doc.RigidBodies)
        {
            WriteText(bw, rb.Name, textEncoding);
            WriteText(bw, rb.NameEnglish, textEncoding);
            WriteSignedIndex(bw, rb.BoneIndex, boneIdxSize);
            bw.Write(rb.Group);
            bw.Write(rb.CollisionMask);
            bw.Write((byte)rb.Shape);
            WriteVector3(bw, rb.Size);
            WriteVector3(bw, rb.Position);
            WriteVector3(bw, rb.Rotation);
            bw.Write(rb.Mass);
            bw.Write(rb.LinearDamping);
            bw.Write(rb.AngularDamping);
            bw.Write(rb.Restitution);
            bw.Write(rb.Friction);
            bw.Write((byte)rb.PhysicsMode);
        }

        // 9. Joints
        bw.Write(doc.Joints.Count);
        foreach (var j in doc.Joints)
        {
            WriteText(bw, j.Name, textEncoding);
            WriteText(bw, j.NameEnglish, textEncoding);
            bw.Write((byte)j.Type);
            WriteSignedIndex(bw, j.RigidBodyA, rbIdxSize);
            WriteSignedIndex(bw, j.RigidBodyB, rbIdxSize);
            WriteVector3(bw, j.Position);
            WriteVector3(bw, j.Rotation);
            WriteVector3(bw, j.LinearLowerLimit);
            WriteVector3(bw, j.LinearUpperLimit);
            WriteVector3(bw, j.AngularLowerLimit);
            WriteVector3(bw, j.AngularUpperLimit);
            WriteVector3(bw, j.LinearSpring);
            WriteVector3(bw, j.AngularSpring);
        }

        // 10. SoftBodies (PMX 2.1)
        if (use21)
        {
            bw.Write(doc.SoftBodies.Count);
            foreach (var sb in doc.SoftBodies)
            {
                WriteText(bw, sb.Name, textEncoding);
                WriteText(bw, sb.NameEnglish, textEncoding);
                bw.Write(sb.Shape);
                WriteSignedIndex(bw, sb.MaterialIndex, matIdxSize);
                bw.Write(sb.Group);
                bw.Write(sb.CollisionMask);
                bw.Write(sb.Flags);
                bw.Write(sb.BLinkDistance);
                bw.Write(sb.ClusterCount);
                bw.Write(sb.TotalMass);
                bw.Write(sb.Margin);
                bw.Write(sb.AeroModel);
                for (int k = 0; k < 12; k++) bw.Write(k < sb.ConfigParams.Length ? sb.ConfigParams[k] : 0f);
                for (int k = 0; k < 6; k++) bw.Write(k < sb.ClusterParams.Length ? sb.ClusterParams[k] : 0f);
                for (int k = 0; k < 4; k++) bw.Write(k < sb.IterationParams.Length ? sb.IterationParams[k] : 0);
                for (int k = 0; k < 3; k++) bw.Write(k < sb.MaterialParams.Length ? sb.MaterialParams[k] : 0f);

                bw.Write(sb.Anchors.Count);
                foreach (var a in sb.Anchors)
                {
                    WriteSignedIndex(bw, a.RigidBodyIndex, rbIdxSize);
                    WriteVertexIndex(bw, a.VertexIndex, vtxIdxSize);
                    bw.Write(a.NearMode);
                }

                bw.Write(sb.PinVertexIndices.Count);
                foreach (int pin in sb.PinVertexIndices)
                    WriteVertexIndex(bw, pin, vtxIdxSize);
            }
        }
    }

    private static byte ComputeVertexIndexSize(int count) => count switch
    {
        <= byte.MaxValue => 1,
        <= ushort.MaxValue => 2,
        _ => 4
    };

    private static byte ComputeSignedIndexSize(int count) => count switch
    {
        <= sbyte.MaxValue => 1,
        <= short.MaxValue => 2,
        _ => 4
    };

    private static void WriteVertexIndex(BinaryWriter bw, int value, byte size)
    {
        switch (size)
        {
            case 1: bw.Write((byte)value); break;
            case 2: bw.Write((ushort)value); break;
            case 4: bw.Write(value); break;
            default: throw new InvalidOperationException($"Unsupported vertex index size: {size}");
        }
    }

    private static void WriteSignedIndex(BinaryWriter bw, int value, byte size)
    {
        switch (size)
        {
            case 1: bw.Write((sbyte)value); break;
            case 2: bw.Write((short)value); break;
            case 4: bw.Write(value); break;
            default: throw new InvalidOperationException($"Unsupported signed index size: {size}");
        }
    }

    private static void WriteText(BinaryWriter bw, string? text, Encoding encoding)
    {
        if (string.IsNullOrEmpty(text))
        {
            bw.Write(0);
            return;
        }
        byte[] bytes = encoding.GetBytes(text);
        bw.Write(bytes.Length);
        bw.Write(bytes);
    }

    private static void WriteVector2(BinaryWriter bw, Vector2 v)
    {
        bw.Write(v.X);
        bw.Write(v.Y);
    }

    private static void WriteVector3(BinaryWriter bw, Vector3 v)
    {
        bw.Write(v.X);
        bw.Write(v.Y);
        bw.Write(v.Z);
    }

    private static void WriteVector4(BinaryWriter bw, Vector4 v)
    {
        bw.Write(v.X);
        bw.Write(v.Y);
        bw.Write(v.Z);
        bw.Write(v.W);
    }

    private static void WriteQuaternion(BinaryWriter bw, Quaternion q)
    {
        bw.Write(q.X);
        bw.Write(q.Y);
        bw.Write(q.Z);
        bw.Write(q.W);
    }
}
