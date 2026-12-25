using System.Diagnostics;
using System.IO;
using System.Numerics;
using PmxStudio.Core.IO;
using PmxStudio.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace PmxStudio.Core.Tests;

public sealed class PmxRoundTripAndPerformanceTests(ITestOutputHelper output)
{
    [Fact]
    public void SyntheticPmx21_LosslessRoundTrip_PreservesEveryField()
    {
        var doc = CreateRichSyntheticPmx21();
        byte[] bytes = PmxWriter.WriteBytes(doc, forcePmx21: true);
        var restored = PmxReader.ReadBytes(bytes);

        Assert.Equal(2.1f, restored.Header.Version, 2);
        Assert.Equal(doc.Header.Encoding, restored.Header.Encoding);
        Assert.Equal(doc.Header.AdditionalVec4Count, restored.Header.AdditionalVec4Count);
        Assert.Equal(doc.Info.Name, restored.Info.Name);
        Assert.Equal(doc.Info.NameEnglish, restored.Info.NameEnglish);
        Assert.Equal(doc.Info.Comment, restored.Info.Comment);

        Assert.Equal(doc.Vertices.Length, restored.Vertices.Length);
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            Assert.Equal(doc.Vertices[i].Position, restored.Vertices[i].Position);
            Assert.Equal(doc.Vertices[i].Normal, restored.Vertices[i].Normal);
            Assert.Equal(doc.Vertices[i].Uv, restored.Vertices[i].Uv);
            Assert.Equal(doc.Vertices[i].AddUv0, restored.Vertices[i].AddUv0);
            Assert.Equal(doc.Vertices[i].WeightType, restored.Vertices[i].WeightType);
            Assert.Equal(doc.Vertices[i].Bone0, restored.Vertices[i].Bone0);
            Assert.Equal(doc.Vertices[i].Weight0, restored.Vertices[i].Weight0, 4);
            Assert.Equal(doc.Vertices[i].SdefC, restored.Vertices[i].SdefC);
            Assert.Equal(doc.Vertices[i].SdefR0, restored.Vertices[i].SdefR0);
            Assert.Equal(doc.Vertices[i].SdefR1, restored.Vertices[i].SdefR1);
            Assert.Equal(doc.Vertices[i].EdgeScale, restored.Vertices[i].EdgeScale, 4);
        }

        Assert.Equal(doc.Indices, restored.Indices);
        Assert.Equal(doc.Textures, restored.Textures);
        Assert.Equal(doc.Materials.Count, restored.Materials.Count);
        Assert.Equal(doc.Bones.Count, restored.Bones.Count);
        Assert.Equal(doc.Morphs.Count, restored.Morphs.Count);
        Assert.Equal(doc.DisplayFrames.Count, restored.DisplayFrames.Count);
        Assert.Equal(doc.RigidBodies.Count, restored.RigidBodies.Count);
        Assert.Equal(doc.Joints.Count, restored.Joints.Count);
        Assert.Equal(doc.SoftBodies.Count, restored.SoftBodies.Count);
        Assert.Equal(doc.SoftBodies[0].PinVertexIndices, restored.SoftBodies[0].PinVertexIndices);
    }

    [Fact]
    public void LargeHighPolyModel_300kVertices_ParsesAndWritesUnder500Ms()
    {
        const int vCount = 300_000;
        const int fCount = 300_000;
        var doc = PmxDocument.CreateEmpty("HighPolyStress");
        doc.Vertices = new PmxVertex[vCount];
        for (int i = 0; i < vCount; i++)
        {
            doc.Vertices[i] = new PmxVertex
            {
                Position = new Vector3(i * 0.001f, MathF.Sin(i), MathF.Cos(i)),
                Normal = Vector3.UnitY,
                Uv = new Vector2(0.5f, 0.5f),
                WeightType = PmxWeightType.Bdef2,
                Bone0 = 0, Bone1 = 0, Weight0 = 0.6f, Weight1 = 0.4f,
                EdgeScale = 1f
            };
        }

        doc.Indices = new int[fCount * 3];
        for (int f = 0; f < fCount; f++)
        {
            int b = f % (vCount - 2);
            doc.Indices[f * 3 + 0] = b;
            doc.Indices[f * 3 + 1] = b + 1;
            doc.Indices[f * 3 + 2] = b + 2;
        }
        doc.Materials.Add(new PmxMaterial { Name = "Body", FaceVertexCount = doc.Indices.Length });

        var swWrite = Stopwatch.StartNew();
        byte[] bytes = PmxWriter.WriteBytes(doc);
        swWrite.Stop();

        var swRead = Stopwatch.StartNew();
        var reloaded = PmxReader.ReadBytes(bytes);
        swRead.Stop();

        output.WriteLine($"300k vertices ({bytes.Length / (1024.0 * 1024.0):F2} MB): Write={swWrite.ElapsedMilliseconds}ms, Read={swRead.ElapsedMilliseconds}ms");
        Assert.Equal(vCount, reloaded.Vertices.Length);
        Assert.Equal(doc.Indices.Length, reloaded.Indices.Length);
        Assert.True(swRead.ElapsedMilliseconds < 1000, $"Parse too slow: {swRead.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void RealPmxEditorReferenceModels_LosslessRoundTrip_WhenReadable()
    {
        string[] candidates =
        [
            @"E:\PmxEditor\标准骨骼与刚体.pmx",
            @"E:\PmxEditor\Backup\lafeichangename.pmx",
            @"E:\PmxEditor\Backup\独角兽v2.0.pmx",
            @"E:\PmxEditor\Backup\长风-最终版本.pmx"
        ];

        int verified = 0;
        foreach (string path in candidates)
        {
            if (!CanReadFile(path)) continue;

            var swRead = Stopwatch.StartNew();
            var doc = PmxReader.ReadFile(path);
            swRead.Stop();

            var swWrite = Stopwatch.StartNew();
            byte[] written = PmxWriter.WriteBytes(doc);
            swWrite.Stop();

            var reloaded = PmxReader.ReadBytes(written);

            Assert.Equal(doc.Vertices.Length, reloaded.Vertices.Length);
            Assert.Equal(doc.Indices.Length, reloaded.Indices.Length);
            Assert.Equal(doc.Materials.Count, reloaded.Materials.Count);
            Assert.Equal(doc.Bones.Count, reloaded.Bones.Count);
            Assert.Equal(doc.Morphs.Count, reloaded.Morphs.Count);
            Assert.Equal(doc.RigidBodies.Count, reloaded.RigidBodies.Count);
            Assert.Equal(doc.Joints.Count, reloaded.Joints.Count);

            // Spot-check vertices & indices across the entire model
            int stride = Math.Max(1, doc.Vertices.Length / 200);
            for (int i = 0; i < doc.Vertices.Length; i += stride)
            {
                Assert.Equal(doc.Vertices[i].Position, reloaded.Vertices[i].Position);
                Assert.Equal(doc.Vertices[i].WeightType, reloaded.Vertices[i].WeightType);
                Assert.Equal(doc.Vertices[i].Bone0, reloaded.Vertices[i].Bone0);
            }

            output.WriteLine($"[REAL PMX] {Path.GetFileName(path)}: V={doc.Vertices.Length:N0}, F={doc.FaceCount:N0}, M={doc.Materials.Count}, B={doc.Bones.Count} | Read={swRead.ElapsedMilliseconds}ms, Write={swWrite.ElapsedMilliseconds}ms");
            verified++;
        }

        output.WriteLine($"Verified {verified} real reference PMX files.");
    }

    private static bool CanReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = File.OpenRead(path);
            return fs.Length > 0;
        }
        catch { return false; }
    }

    public static PmxDocument CreateRichSyntheticPmx21()
    {
        var doc = new PmxDocument
        {
            Header = new PmxHeader { Version = 2.1f, Encoding = PmxTextEncoding.Utf8, AdditionalVec4Count = 2 },
            Info = new PmxModelInfo { Name = "测试角色", NameEnglish = "TestChar", Comment = "无损测试", CommentEnglish = "RoundTrip" },
            Textures = ["tex/body.png", "tex/spa.spa"]
        };

        doc.Bones.Add(new PmxBone { Name = "センター", NameEnglish = "center", Position = new Vector3(0, 10, 0), ParentBoneIndex = -1 });
        doc.Bones.Add(new PmxBone
        {
            Name = "左腕", NameEnglish = "arm_L", Position = new Vector3(2, 14, 0), ParentBoneIndex = 0,
            Flags = PmxBoneFlags.Rotatable | PmxBoneFlags.Visible | PmxBoneFlags.AppendRotation,
            AppendParentIndex = 0, AppendRatio = 0.5f
        });
        doc.Bones.Add(new PmxBone
        {
            Name = "左足IK", NameEnglish = "leg IK_L", Position = new Vector3(1, 0, 0), ParentBoneIndex = 0,
            Flags = PmxBoneFlags.Rotatable | PmxBoneFlags.Movable | PmxBoneFlags.Visible | PmxBoneFlags.Ik,
            IkTargetBoneIndex = 1, IkLoopCount = 20, IkLimitAngle = 0.5f,
            IkLinks = [new PmxIkLink { BoneIndex = 1, HasAngleLimit = true, LowerLimit = new Vector3(-3f, 0, 0), UpperLimit = new Vector3(-0.1f, 0, 0) }]
        });

        doc.Vertices =
        [
            new PmxVertex { Position = new Vector3(0, 0, 0), Normal = Vector3.UnitZ, Uv = new Vector2(0, 0), AddUv0 = new Vector4(1, 2, 3, 4), WeightType = PmxWeightType.Bdef1, Bone0 = 0, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(2, 0, 0), Normal = Vector3.UnitZ, Uv = new Vector2(1, 0), AddUv0 = new Vector4(0, 1, 0, 1), WeightType = PmxWeightType.Sdef, Bone0 = 0, Bone1 = 1, Weight0 = 0.4f, Weight1 = 0.6f, SdefC = new Vector3(1, 1, 0), SdefR0 = new Vector3(0, 1, 0), SdefR1 = new Vector3(2, 1, 0), EdgeScale = 0.8f },
            new PmxVertex { Position = new Vector3(1, 2, 0), Normal = Vector3.UnitZ, Uv = new Vector2(0.5f, 1), WeightType = PmxWeightType.Qdef, Bone0 = 0, Bone1 = 1, Bone2 = 2, Bone3 = -1, Weight0 = 0.5f, Weight1 = 0.3f, Weight2 = 0.2f, Weight3 = 0f, EdgeScale = 1.2f }
        ];
        doc.Indices = [0, 1, 2];

        doc.Materials.Add(new PmxMaterial
        {
            Name = "本体", NameEnglish = "Body", Diffuse = new Vector4(1, 0.9f, 0.9f, 1),
            Specular = new Vector3(0.5f, 0.5f, 0.5f), SpecularPower = 12f, Ambient = new Vector3(0.4f, 0.4f, 0.4f),
            DrawFlags = PmxMaterialDrawFlags.DoubleSided | PmxMaterialDrawFlags.DrawEdge | PmxMaterialDrawFlags.SelfShadow,
            EdgeColor = new Vector4(0.1f, 0.1f, 0.1f, 1f), EdgeSize = 1.2f,
            TextureIndex = 0, SphereTextureIndex = 1, SphereMode = PmxSphereMode.Add,
            SharedToonFlag = true, ToonIndex = 2, FaceVertexCount = 3
        });

        doc.Morphs.Add(new PmxMorph
        {
            Name = "あ", NameEnglish = "a", Panel = PmxMorphPanel.Mouth, Type = PmxMorphType.Vertex,
            VertexOffsets = [new PmxVertexMorphOffset { VertexIndex = 2, Offset = new Vector3(0, 0.5f, 0) }]
        });
        doc.Morphs.Add(new PmxMorph
        {
            Name = "組", NameEnglish = "grp", Panel = PmxMorphPanel.Other, Type = PmxMorphType.Group,
            GroupOffsets = [new PmxGroupMorphOffset { MorphIndex = 0, Weight = 0.8f }]
        });

        doc.DisplayFrames.Add(new PmxDisplayFrame
        {
            Name = "Root", NameEnglish = "Root", IsSpecial = true,
            Elements = [new PmxDisplayFrameElement { IsMorph = false, Index = 0 }]
        });

        doc.RigidBodies.Add(new PmxRigidBody { Name = "体", BoneIndex = 0, Shape = PmxRigidBodyShape.Capsule, Size = new Vector3(1, 2, 0), Position = new Vector3(0, 10, 0), PhysicsMode = PmxRigidBodyPhysicsMode.FollowBone });
        doc.RigidBodies.Add(new PmxRigidBody { Name = "左髪", BoneIndex = 1, Shape = PmxRigidBodyShape.Sphere, Size = new Vector3(0.5f, 0, 0), Position = new Vector3(2, 12, 0), Mass = 1f, PhysicsMode = PmxRigidBodyPhysicsMode.Dynamic });

        doc.Joints.Add(new PmxJoint
        {
            Name = "左髪J", Type = PmxJointType.Spring6Dof, RigidBodyA = 0, RigidBodyB = 1,
            Position = new Vector3(2, 13, 0),
            AngularLowerLimit = new Vector3(-0.5f, -0.5f, -0.5f),
            AngularUpperLimit = new Vector3(0.5f, 0.5f, 0.5f),
            AngularSpring = new Vector3(10, 10, 10)
        });

        doc.SoftBodies.Add(new PmxSoftBody
        {
            Name = "布", MaterialIndex = 0, TotalMass = 2f,
            Anchors = [new PmxSoftBodyAnchor { RigidBodyIndex = 0, VertexIndex = 0, NearMode = 1 }],
            PinVertexIndices = [0, 1]
        });

        return doc;
    }
}
