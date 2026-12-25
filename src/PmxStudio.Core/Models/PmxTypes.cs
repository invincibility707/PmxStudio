using System.Numerics;

namespace PmxStudio.Core.Models;

public enum PmxTextEncoding : byte
{
    Utf16Le = 0,
    Utf8 = 1
}

public enum PmxWeightType : byte
{
    Bdef1 = 0,
    Bdef2 = 1,
    Bdef4 = 2,
    Sdef = 3,
    Qdef = 4
}

[Flags]
public enum PmxMaterialDrawFlags : byte
{
    None = 0,
    DoubleSided = 1 << 0,
    GroundShadow = 1 << 1,
    SelfShadowMap = 1 << 2,
    SelfShadow = 1 << 3,
    DrawEdge = 1 << 4,
    VertexColor = 1 << 5,
    PointDraw = 1 << 6,
    LineDraw = 1 << 7
}

public enum PmxSphereMode : byte
{
    None = 0,
    Multiply = 1,
    Add = 2,
    SubTex = 3
}

[Flags]
public enum PmxBoneFlags : ushort
{
    None = 0,
    ConnectionByBone = 0x0001,
    Rotatable = 0x0002,
    Movable = 0x0004,
    Visible = 0x0008,
    Controllable = 0x0010,
    Ik = 0x0020,
    LocalAppend = 0x0080,
    AppendRotation = 0x0100,
    AppendMove = 0x0200,
    FixedAxis = 0x0400,
    LocalAxis = 0x0800,
    AfterPhysics = 0x1000,
    ExternalParent = 0x2000
}

public enum PmxMorphPanel : byte
{
    System = 0,
    Eyebrow = 1,
    Eye = 2,
    Mouth = 3,
    Other = 4
}

public enum PmxMorphType : byte
{
    Group = 0,
    Vertex = 1,
    Bone = 2,
    Uv = 3,
    AdditionalUv1 = 4,
    AdditionalUv2 = 5,
    AdditionalUv3 = 6,
    AdditionalUv4 = 7,
    Material = 8,
    Flip = 9,
    Impulse = 10
}

public enum PmxRigidBodyShape : byte
{
    Sphere = 0,
    Box = 1,
    Capsule = 2
}

public enum PmxRigidBodyPhysicsMode : byte
{
    FollowBone = 0,
    Dynamic = 1,
    DynamicWithBonePosition = 2
}

public enum PmxJointType : byte
{
    Spring6Dof = 0,
    Generic6Dof = 1,
    Point2Point = 2,
    ConeTwist = 3,
    Slider = 4,
    Hinge = 5
}

public sealed class PmxHeader
{
    public float Version { get; set; } = 2.0f;
    public PmxTextEncoding Encoding { get; set; } = PmxTextEncoding.Utf16Le;
    public byte AdditionalVec4Count { get; set; }
    public byte VertexIndexSize { get; set; } = 2;
    public byte TextureIndexSize { get; set; } = 1;
    public byte MaterialIndexSize { get; set; } = 1;
    public byte BoneIndexSize { get; set; } = 2;
    public byte MorphIndexSize { get; set; } = 2;
    public byte RigidBodyIndexSize { get; set; } = 2;

    public PmxHeader Clone() => (PmxHeader)MemberwiseClone();
}

public sealed class PmxModelInfo
{
    public string Name { get; set; } = string.Empty;
    public string NameEnglish { get; set; } = string.Empty;
    public string Comment { get; set; } = string.Empty;
    public string CommentEnglish { get; set; } = string.Empty;

    public PmxModelInfo Clone() => (PmxModelInfo)MemberwiseClone();
}

public struct PmxVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 Uv;
    public Vector4 AddUv0;
    public Vector4 AddUv1;
    public Vector4 AddUv2;
    public Vector4 AddUv3;
    public PmxWeightType WeightType;
    public int Bone0;
    public int Bone1;
    public int Bone2;
    public int Bone3;
    public float Weight0;
    public float Weight1;
    public float Weight2;
    public float Weight3;
    public Vector3 SdefC;
    public Vector3 SdefR0;
    public Vector3 SdefR1;
    public float EdgeScale;

    public readonly int GetBoneIndex(int slot) => slot switch
    {
        0 => Bone0,
        1 => Bone1,
        2 => Bone2,
        3 => Bone3,
        _ => -1
    };

    public readonly float GetBoneWeight(int slot) => slot switch
    {
        0 => Weight0,
        1 => Weight1,
        2 => Weight2,
        3 => Weight3,
        _ => 0f
    };

    public void SetBoneSlot(int slot, int boneIndex, float weight)
    {
        switch (slot)
        {
            case 0: Bone0 = boneIndex; Weight0 = weight; break;
            case 1: Bone1 = boneIndex; Weight1 = weight; break;
            case 2: Bone2 = boneIndex; Weight2 = weight; break;
            case 3: Bone3 = boneIndex; Weight3 = weight; break;
        }
    }

    public readonly float GetWeightForBone(int boneIndex)
    {
        if (boneIndex < 0) return 0f;
        float sum = 0f;
        int slots = WeightType switch
        {
            PmxWeightType.Bdef1 => 1,
            PmxWeightType.Bdef2 or PmxWeightType.Sdef => 2,
            _ => 4
        };
        if (slots >= 1 && Bone0 == boneIndex) sum += Weight0;
        if (slots >= 2 && Bone1 == boneIndex) sum += Weight1;
        if (slots >= 3 && Bone2 == boneIndex) sum += Weight2;
        if (slots >= 4 && Bone3 == boneIndex) sum += Weight3;
        return sum;
    }

    public readonly float WeightSum => WeightType switch
    {
        PmxWeightType.Bdef1 => Weight0,
        PmxWeightType.Bdef2 or PmxWeightType.Sdef => Weight0 + Weight1,
        _ => Weight0 + Weight1 + Weight2 + Weight3
    };

    public void NormalizeWeights()
    {
        switch (WeightType)
        {
            case PmxWeightType.Bdef1:
                Weight0 = 1f;
                Weight1 = Weight2 = Weight3 = 0f;
                Bone1 = Bone2 = Bone3 = -1;
                break;
            case PmxWeightType.Bdef2:
            case PmxWeightType.Sdef:
            {
                float w0 = MathF.Max(0f, Weight0);
                float w1 = MathF.Max(0f, Weight1);
                float sum = w0 + w1;
                if (sum <= 1e-6f)
                {
                    Weight0 = 1f;
                    Weight1 = 0f;
                }
                else
                {
                    Weight0 = w0 / sum;
                    Weight1 = 1f - Weight0;
                }
                Weight2 = Weight3 = 0f;
                Bone2 = Bone3 = -1;
                break;
            }
            default:
            {
                float w0 = Bone0 >= 0 ? MathF.Max(0f, Weight0) : 0f;
                float w1 = Bone1 >= 0 ? MathF.Max(0f, Weight1) : 0f;
                float w2 = Bone2 >= 0 ? MathF.Max(0f, Weight2) : 0f;
                float w3 = Bone3 >= 0 ? MathF.Max(0f, Weight3) : 0f;
                float sum = w0 + w1 + w2 + w3;
                if (sum <= 1e-6f)
                {
                    Weight0 = 1f;
                    Weight1 = Weight2 = Weight3 = 0f;
                }
                else
                {
                    float inv = 1f / sum;
                    Weight0 = w0 * inv;
                    Weight1 = w1 * inv;
                    Weight2 = w2 * inv;
                    Weight3 = w3 * inv;
                }
                break;
            }
        }
    }
}

public sealed class PmxMaterial
{
    public string Name { get; set; } = string.Empty;
    public string NameEnglish { get; set; } = string.Empty;
    public Vector4 Diffuse { get; set; } = Vector4.One;
    public Vector3 Specular { get; set; } = Vector3.Zero;
    public float SpecularPower { get; set; } = 5f;
    public Vector3 Ambient { get; set; } = new(0.5f, 0.5f, 0.5f);
    public PmxMaterialDrawFlags DrawFlags { get; set; } =
        PmxMaterialDrawFlags.GroundShadow | PmxMaterialDrawFlags.SelfShadowMap | PmxMaterialDrawFlags.SelfShadow;
    public Vector4 EdgeColor { get; set; } = new(0f, 0f, 0f, 1f);
    public float EdgeSize { get; set; } = 1f;
    public int TextureIndex { get; set; } = -1;
    public int SphereTextureIndex { get; set; } = -1;
    public PmxSphereMode SphereMode { get; set; } = PmxSphereMode.None;
    public bool SharedToonFlag { get; set; }
    public int ToonIndex { get; set; } = -1;
    public string Memo { get; set; } = string.Empty;
    public int FaceVertexCount { get; set; }

    // Non-serialized viewport visibility toggle
    public bool IsVisible { get; set; } = true;

    public PmxMaterial Clone() => (PmxMaterial)MemberwiseClone();
}

public sealed class PmxIkLink
{
    public int BoneIndex { get; set; } = -1;
    public bool HasAngleLimit { get; set; }
    public Vector3 LowerLimit { get; set; }
    public Vector3 UpperLimit { get; set; }

    public PmxIkLink Clone() => (PmxIkLink)MemberwiseClone();
}

public sealed class PmxBone
{
    public string Name { get; set; } = string.Empty;
    public string NameEnglish { get; set; } = string.Empty;
    public Vector3 Position { get; set; }
    public int ParentBoneIndex { get; set; } = -1;
    public int DeformHierarchy { get; set; }
    public PmxBoneFlags Flags { get; set; } = PmxBoneFlags.Rotatable | PmxBoneFlags.Visible | PmxBoneFlags.Controllable;

    public Vector3 TailPositionOffset { get; set; }
    public int TailBoneIndex { get; set; } = -1;

    public int AppendParentIndex { get; set; } = -1;
    public float AppendRatio { get; set; }

    public Vector3 FixedAxis { get; set; }
    public Vector3 LocalAxisX { get; set; } = Vector3.UnitX;
    public Vector3 LocalAxisZ { get; set; } = Vector3.UnitZ;
    public int ExternalParentKey { get; set; }

    public int IkTargetBoneIndex { get; set; } = -1;
    public int IkLoopCount { get; set; }
    public float IkLimitAngle { get; set; }
    public List<PmxIkLink> IkLinks { get; set; } = [];

    public PmxBone Clone()
    {
        var copy = (PmxBone)MemberwiseClone();
        copy.IkLinks = IkLinks.Select(l => l.Clone()).ToList();
        return copy;
    }
}

public struct PmxGroupMorphOffset
{
    public int MorphIndex;
    public float Weight;
}

public struct PmxVertexMorphOffset
{
    public int VertexIndex;
    public Vector3 Offset;
}

public struct PmxBoneMorphOffset
{
    public int BoneIndex;
    public Vector3 Translation;
    public Quaternion Rotation;
}

public struct PmxUvMorphOffset
{
    public int VertexIndex;
    public Vector4 Offset;
}

public struct PmxMaterialMorphOffset
{
    public int MaterialIndex;
    public byte Operation; // 0 = Multiply, 1 = Add
    public Vector4 Diffuse;
    public Vector3 Specular;
    public float SpecularPower;
    public Vector3 Ambient;
    public Vector4 EdgeColor;
    public float EdgeSize;
    public Vector4 TextureTint;
    public Vector4 SphereTint;
    public Vector4 ToonTint;
}

public struct PmxImpulseMorphOffset
{
    public int RigidBodyIndex;
    public byte IsLocal;
    public Vector3 Velocity;
    public Vector3 Torque;
}

public sealed class PmxMorph
{
    public string Name { get; set; } = string.Empty;
    public string NameEnglish { get; set; } = string.Empty;
    public PmxMorphPanel Panel { get; set; } = PmxMorphPanel.Other;
    public PmxMorphType Type { get; set; } = PmxMorphType.Vertex;

    public List<PmxGroupMorphOffset> GroupOffsets { get; set; } = [];
    public List<PmxVertexMorphOffset> VertexOffsets { get; set; } = [];
    public List<PmxBoneMorphOffset> BoneOffsets { get; set; } = [];
    public List<PmxUvMorphOffset> UvOffsets { get; set; } = [];
    public List<PmxMaterialMorphOffset> MaterialOffsets { get; set; } = [];
    public List<PmxImpulseMorphOffset> ImpulseOffsets { get; set; } = [];

    public int OffsetCount => Type switch
    {
        PmxMorphType.Group or PmxMorphType.Flip => GroupOffsets.Count,
        PmxMorphType.Vertex => VertexOffsets.Count,
        PmxMorphType.Bone => BoneOffsets.Count,
        PmxMorphType.Uv or PmxMorphType.AdditionalUv1 or PmxMorphType.AdditionalUv2
            or PmxMorphType.AdditionalUv3 or PmxMorphType.AdditionalUv4 => UvOffsets.Count,
        PmxMorphType.Material => MaterialOffsets.Count,
        PmxMorphType.Impulse => ImpulseOffsets.Count,
        _ => 0
    };

    public PmxMorph Clone() => new()
    {
        Name = Name,
        NameEnglish = NameEnglish,
        Panel = Panel,
        Type = Type,
        GroupOffsets = [.. GroupOffsets],
        VertexOffsets = [.. VertexOffsets],
        BoneOffsets = [.. BoneOffsets],
        UvOffsets = [.. UvOffsets],
        MaterialOffsets = [.. MaterialOffsets],
        ImpulseOffsets = [.. ImpulseOffsets]
    };
}

public struct PmxDisplayFrameElement
{
    public bool IsMorph;
    public int Index;
}

public sealed class PmxDisplayFrame
{
    public string Name { get; set; } = string.Empty;
    public string NameEnglish { get; set; } = string.Empty;
    public bool IsSpecial { get; set; }
    public List<PmxDisplayFrameElement> Elements { get; set; } = [];

    public PmxDisplayFrame Clone() => new()
    {
        Name = Name,
        NameEnglish = NameEnglish,
        IsSpecial = IsSpecial,
        Elements = [.. Elements]
    };
}

public sealed class PmxRigidBody
{
    public string Name { get; set; } = string.Empty;
    public string NameEnglish { get; set; } = string.Empty;
    public int BoneIndex { get; set; } = -1;
    public byte Group { get; set; }
    public ushort CollisionMask { get; set; } = 0xFFFF;
    public PmxRigidBodyShape Shape { get; set; } = PmxRigidBodyShape.Sphere;
    public Vector3 Size { get; set; } = new(1f, 1f, 1f);
    public Vector3 Position { get; set; }
    public Vector3 Rotation { get; set; } // Euler radians (ZXY in MMD/Bullet)
    public float Mass { get; set; } = 1f;
    public float LinearDamping { get; set; } = 0.5f;
    public float AngularDamping { get; set; } = 0.5f;
    public float Restitution { get; set; }
    public float Friction { get; set; } = 0.5f;
    public PmxRigidBodyPhysicsMode PhysicsMode { get; set; } = PmxRigidBodyPhysicsMode.FollowBone;

    public PmxRigidBody Clone() => (PmxRigidBody)MemberwiseClone();
}

public sealed class PmxJoint
{
    public string Name { get; set; } = string.Empty;
    public string NameEnglish { get; set; } = string.Empty;
    public PmxJointType Type { get; set; } = PmxJointType.Spring6Dof;
    public int RigidBodyA { get; set; } = -1;
    public int RigidBodyB { get; set; } = -1;
    public Vector3 Position { get; set; }
    public Vector3 Rotation { get; set; }
    public Vector3 LinearLowerLimit { get; set; }
    public Vector3 LinearUpperLimit { get; set; }
    public Vector3 AngularLowerLimit { get; set; }
    public Vector3 AngularUpperLimit { get; set; }
    public Vector3 LinearSpring { get; set; }
    public Vector3 AngularSpring { get; set; }

    public PmxJoint Clone() => (PmxJoint)MemberwiseClone();
}

public struct PmxSoftBodyAnchor
{
    public int RigidBodyIndex;
    public int VertexIndex;
    public byte NearMode;
}

public sealed class PmxSoftBody
{
    public string Name { get; set; } = string.Empty;
    public string NameEnglish { get; set; } = string.Empty;
    public byte Shape { get; set; }
    public int MaterialIndex { get; set; } = -1;
    public byte Group { get; set; }
    public ushort CollisionMask { get; set; } = 0xFFFF;
    public byte Flags { get; set; }
    public int BLinkDistance { get; set; }
    public int ClusterCount { get; set; }
    public float TotalMass { get; set; }
    public float Margin { get; set; }
    public int AeroModel { get; set; }
    public float[] ConfigParams { get; set; } = new float[12];
    public float[] ClusterParams { get; set; } = new float[6];
    public int[] IterationParams { get; set; } = new int[4];
    public float[] MaterialParams { get; set; } = new float[3];
    public List<PmxSoftBodyAnchor> Anchors { get; set; } = [];
    public List<int> PinVertexIndices { get; set; } = [];

    public PmxSoftBody Clone() => new()
    {
        Name = Name,
        NameEnglish = NameEnglish,
        Shape = Shape,
        MaterialIndex = MaterialIndex,
        Group = Group,
        CollisionMask = CollisionMask,
        Flags = Flags,
        BLinkDistance = BLinkDistance,
        ClusterCount = ClusterCount,
        TotalMass = TotalMass,
        Margin = Margin,
        AeroModel = AeroModel,
        ConfigParams = [.. ConfigParams],
        ClusterParams = [.. ClusterParams],
        IterationParams = [.. IterationParams],
        MaterialParams = [.. MaterialParams],
        Anchors = [.. Anchors],
        PinVertexIndices = [.. PinVertexIndices]
    };
}
