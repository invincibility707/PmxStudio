using System.Numerics;

namespace PmxStudio.Core.Models;

public sealed class PmxDocument
{
    public string? FilePath { get; set; }
    public string BaseDirectory => string.IsNullOrEmpty(FilePath)
        ? string.Empty
        : Path.GetDirectoryName(FilePath) ?? string.Empty;

    public PmxHeader Header { get; set; } = new();
    public PmxModelInfo Info { get; set; } = new();
    public PmxVertex[] Vertices { get; set; } = [];
    public int[] Indices { get; set; } = [];
    public List<string> Textures { get; set; } = [];
    public List<PmxMaterial> Materials { get; set; } = [];
    public List<PmxBone> Bones { get; set; } = [];
    public List<PmxMorph> Morphs { get; set; } = [];
    public List<PmxDisplayFrame> DisplayFrames { get; set; } = [];
    public List<PmxRigidBody> RigidBodies { get; set; } = [];
    public List<PmxJoint> Joints { get; set; } = [];
    public List<PmxSoftBody> SoftBodies { get; set; } = [];

    public bool IsDirty { get; set; }

    public int FaceCount => Indices.Length / 3;

    public bool RequiresPmx21()
    {
        if (SoftBodies.Count > 0) return true;
        foreach (var v in Vertices)
        {
            if (v.WeightType == PmxWeightType.Qdef) return true;
        }
        foreach (var m in Morphs)
        {
            if (m.Type is PmxMorphType.Flip or PmxMorphType.Impulse) return true;
        }
        foreach (var j in Joints)
        {
            if (j.Type != PmxJointType.Spring6Dof) return true;
        }
        foreach (var mat in Materials)
        {
            if ((mat.DrawFlags & (PmxMaterialDrawFlags.VertexColor | PmxMaterialDrawFlags.PointDraw | PmxMaterialDrawFlags.LineDraw)) != 0)
                return true;
        }
        return false;
    }

    public (Vector3 Min, Vector3 Max, Vector3 Center, float Radius) ComputeBounds()
    {
        if (Vertices.Length == 0)
        {
            return (new Vector3(-5, 0, -5), new Vector3(5, 20, 5), new Vector3(0, 10, 0), 12f);
        }

        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        for (int i = 0; i < Vertices.Length; i++)
        {
            var p = Vertices[i].Position;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        if (min.X > max.X)
        {
            return (new Vector3(-5, 0, -5), new Vector3(5, 20, 5), new Vector3(0, 10, 0), 12f);
        }

        var center = (min + max) * 0.5f;
        var radius = MathF.Max(1f, (max - min).Length() * 0.5f);
        return (min, max, center, radius);
    }

    public (int StartIndex, int Count) GetMaterialIndexRange(int materialIndex)
    {
        int offset = 0;
        for (int i = 0; i < Materials.Count; i++)
        {
            int count = Materials[i].FaceVertexCount;
            if (i == materialIndex)
                return (offset, count);
            offset += count;
        }
        return (0, 0);
    }

    public int GetMaterialIndexForFace(int faceIndex)
    {
        int vertexSlot = faceIndex * 3;
        int offset = 0;
        for (int i = 0; i < Materials.Count; i++)
        {
            int next = offset + Materials[i].FaceVertexCount;
            if (vertexSlot >= offset && vertexSlot < next)
                return i;
            offset = next;
        }
        return -1;
    }

    public HashSet<int> GetVerticesInMaterial(int materialIndex)
    {
        var set = new HashSet<int>();
        var (start, count) = GetMaterialIndexRange(materialIndex);
        int end = Math.Min(Indices.Length, start + count);
        for (int i = start; i < end; i++)
        {
            int vi = Indices[i];
            if ((uint)vi < (uint)Vertices.Length)
                set.Add(vi);
        }
        return set;
    }

    public PmxDocument DeepClone()
    {
        return new PmxDocument
        {
            FilePath = FilePath,
            Header = Header.Clone(),
            Info = Info.Clone(),
            Vertices = (PmxVertex[])Vertices.Clone(),
            Indices = (int[])Indices.Clone(),
            Textures = [.. Textures],
            Materials = Materials.Select(m => m.Clone()).ToList(),
            Bones = Bones.Select(b => b.Clone()).ToList(),
            Morphs = Morphs.Select(m => m.Clone()).ToList(),
            DisplayFrames = DisplayFrames.Select(d => d.Clone()).ToList(),
            RigidBodies = RigidBodies.Select(r => r.Clone()).ToList(),
            Joints = Joints.Select(j => j.Clone()).ToList(),
            SoftBodies = SoftBodies.Select(s => s.Clone()).ToList(),
            IsDirty = IsDirty
        };
    }

    public void CopyFrom(PmxDocument source)
    {
        Header = source.Header.Clone();
        Info = source.Info.Clone();
        Vertices = (PmxVertex[])source.Vertices.Clone();
        Indices = (int[])source.Indices.Clone();
        Textures = [.. source.Textures];
        Materials = source.Materials.Select(m => m.Clone()).ToList();
        Bones = source.Bones.Select(b => b.Clone()).ToList();
        Morphs = source.Morphs.Select(m => m.Clone()).ToList();
        DisplayFrames = source.DisplayFrames.Select(d => d.Clone()).ToList();
        RigidBodies = source.RigidBodies.Select(r => r.Clone()).ToList();
        Joints = source.Joints.Select(j => j.Clone()).ToList();
        SoftBodies = source.SoftBodies.Select(s => s.Clone()).ToList();
    }

    public static PmxDocument CreateEmpty(string name = "新建模型")
    {
        var doc = new PmxDocument
        {
            Header = new PmxHeader { Version = 2.0f, Encoding = PmxTextEncoding.Utf16Le },
            Info = new PmxModelInfo { Name = name, NameEnglish = "NewModel" }
        };
        doc.Bones.Add(new PmxBone
        {
            Name = "全ての親",
            NameEnglish = "mother",
            Flags = PmxBoneFlags.Rotatable | PmxBoneFlags.Movable | PmxBoneFlags.Visible | PmxBoneFlags.Controllable
        });
        doc.DisplayFrames.Add(new PmxDisplayFrame
        {
            Name = "Root",
            NameEnglish = "Root",
            IsSpecial = true,
            Elements = [new PmxDisplayFrameElement { IsMorph = false, Index = 0 }]
        });
        doc.DisplayFrames.Add(new PmxDisplayFrame
        {
            Name = "表情",
            NameEnglish = "Exp",
            IsSpecial = true
        });
        return doc;
    }
}
