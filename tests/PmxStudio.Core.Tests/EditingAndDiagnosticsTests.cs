using System.Numerics;
using PmxStudio.Core.Models;
using PmxStudio.Core.Tools;
using PmxStudio.Core.Undo;
using Xunit;

namespace PmxStudio.Core.Tests;

public sealed class EditingAndDiagnosticsTests
{
    [Fact]
    public void DeleteMaterialAndOrphans_RemapsFacesAndMorphsCleanly()
    {
        var doc = BuildTwoMaterialModel();
        Assert.Equal(6, doc.Vertices.Length);
        Assert.Equal(2, doc.Materials.Count);

        // Delete material 0 (vertices 0,1,2) -> material 1 (old vertices 3,4,5) should become 0,1,2!
        int removed = ModelingOperations.DeleteMaterialsAndOrphans(doc, [0]);
        Assert.Equal(1, removed);
        Assert.Single(doc.Materials);
        Assert.Equal("Jacket", doc.Materials[0].Name);
        Assert.Equal(3, doc.Vertices.Length);
        Assert.Equal([0, 1, 2], doc.Indices);

        // Morph offset that pointed to old vertex 4 must now point to vertex 1
        Assert.Single(doc.Morphs[0].VertexOffsets);
        Assert.Equal(1, doc.Morphs[0].VertexOffsets[0].VertexIndex);
    }

    [Fact]
    public void SplitSelectedToNewMaterial_ExtractsSelectedFacesCleanly()
    {
        var doc = BuildTwoMaterialModel();
        int newMat = ModelingOperations.SplitSelectedToNewMaterial(doc, [0, 1, 2], "SplitPart");
        Assert.Equal(2, newMat);
        Assert.Equal(3, doc.Materials.Count);
        Assert.Equal(0, doc.Materials[0].FaceVertexCount);
        Assert.Equal(3, doc.Materials[2].FaceVertexCount);
        Assert.Equal(doc.Indices.Length, doc.Materials.Sum(m => m.FaceVertexCount));
    }

    [Fact]
    public void MoveBone_RemapsAllVertexWeightsParentAndRigidBodyRefs()
    {
        var doc = BuildTwoMaterialModel();
        // Bones: [0]=Root, [1]=Upper, [2]=ArmL
        // Move ArmL (2) -> index 1
        bool moved = ModelingOperations.MoveBone(doc, 2, 1);
        Assert.True(moved);
        Assert.Equal("左腕", doc.Bones[1].Name);
        Assert.Equal("上半身", doc.Bones[2].Name);
        // ArmL parent was Upper (old 1 -> now 2)
        Assert.Equal(2, doc.Bones[1].ParentBoneIndex);
        // Vertices 3..5 were bound to old bone 2 -> now bone 1
        Assert.Equal(1, doc.Vertices[3].Bone0);
        // RigidBody 1 was linked to old bone 2 -> now bone 1
        Assert.Equal(1, doc.RigidBodies[1].BoneIndex);
    }

    [Fact]
    public void MirrorBonesAndRigidBodiesX_FlipsCoordinatesAndSideNames()
    {
        var doc = BuildTwoMaterialModel();
        var createdBones = ModelingOperations.MirrorBonesX(doc, [2]); // 左腕 at X=2
        Assert.Single(createdBones);
        var rightArm = doc.Bones[createdBones[0]];
        Assert.Equal("右腕", rightArm.Name);
        Assert.Equal("arm_R", rightArm.NameEnglish);
        Assert.Equal(-2f, rightArm.Position.X, 4);

        var createdRbs = ModelingOperations.MirrorRigidBodiesAndJointsX(doc, [1]);
        Assert.Single(createdRbs);
        var rightRb = doc.RigidBodies[createdRbs[0]];
        Assert.Equal("右腕剛体", rightRb.Name);
        Assert.Equal(createdBones[0], rightRb.BoneIndex);
        Assert.Equal(-2f, rightRb.Position.X, 4);
    }

    [Fact]
    public void TransferWeights_CopiesNormalizedWeightsFromNearestSourceVertices()
    {
        var doc = BuildTwoMaterialModel();
        // Reset vertex 3..5 weights to bone 0, then transfer from vertices 0..2 (bound to bone 1)
        for (int i = 3; i < 6; i++)
        {
            doc.Vertices[i].Position = doc.Vertices[i - 3].Position + new Vector3(0.01f, 0, 0);
            doc.Vertices[i].Bone0 = 0;
            doc.Vertices[i].Weight0 = 1f;
        }

        int updated = ModelingOperations.TransferWeights(doc, [3, 4, 5], doc, [0, 1, 2], kNearest: 2);
        Assert.Equal(3, updated);
        Assert.Equal(1, doc.Vertices[3].Bone0);
        Assert.Equal(1f, doc.Vertices[3].WeightSum, 3);
    }

    [Fact]
    public void Diagnostics_DetectsCriticalErrorsAndAutoFixResolvesThem()
    {
        var doc = BuildTwoMaterialModel();
        // Inject 4 classic broken PMX issues:
        // 1. Orphan vertex
        var list = doc.Vertices.ToList();
        list.Add(new PmxVertex { Position = new Vector3(99, 99, 99), WeightType = PmxWeightType.Bdef1, Bone0 = 0, Weight0 = 1f });
        doc.Vertices = [.. list];
        // 2. Unnormalized weight
        doc.Vertices[0].WeightType = PmxWeightType.Bdef2;
        doc.Vertices[0].Bone0 = 0; doc.Vertices[0].Bone1 = 1;
        doc.Vertices[0].Weight0 = 0.2f; doc.Vertices[0].Weight1 = 0.2f;
        // 3. Broken Joint missing RigidBodyB (MMD crash!)
        doc.Joints.Add(new PmxJoint { Name = "BrokenJoint", RigidBodyA = 0, RigidBodyB = -1 });
        // 4. Bone parent cycle (0 -> 1 -> 0)
        doc.Bones[0].ParentBoneIndex = 1;

        var reportBefore = ModelDiagnostics.Analyze(doc);
        Assert.Contains(reportBefore, d => d.Code == "ORPHAN_VERTICES");
        Assert.Contains(reportBefore, d => d.Code == "WEIGHT_NOT_NORMALIZED");
        Assert.Contains(reportBefore, d => d.Code == "JOINT_MISSING_RB");
        Assert.Contains(reportBefore, d => d.Code == "BONE_CYCLE");

        int fixedCount = ModelDiagnostics.AutoFixAll(doc);
        Assert.True(fixedCount >= 4);

        var reportAfter = ModelDiagnostics.Analyze(doc);
        Assert.DoesNotContain(reportAfter, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(reportAfter, d => d.Code == "ORPHAN_VERTICES");
        Assert.Equal(1f, doc.Vertices[0].WeightSum, 3);
    }

    [Fact]
    public void UndoManager_DeltaVertexAndStructuralCommands_UndoRedoAndJumpCleanly()
    {
        var doc = BuildTwoMaterialModel();
        var undo = new UndoManager();

        // Step 0: Vertex delta move
        var beforeV = new[] { doc.Vertices[0] };
        doc.Vertices[0].Position += new Vector3(5, 0, 0);
        var afterV = new[] { doc.Vertices[0] };
        undo.PushAlreadyExecuted(new VertexDeltaCommand(doc, "Move V0", [0], beforeV, afterV));

        // Step 1: Structural delete material
        var snapBefore = doc.DeepClone();
        ModelingOperations.DeleteMaterialsAndOrphans(doc, [1]);
        var snapAfter = doc.DeepClone();
        undo.PushAlreadyExecuted(new DocumentSnapshotCommand(doc, "Delete Jacket", snapBefore, snapAfter));

        Assert.Single(doc.Materials);
        Assert.Equal(5f, doc.Vertices[0].Position.X, 4);

        // Jump all the way back to initial state (-1)
        undo.JumpTo(-1);
        Assert.Equal(2, doc.Materials.Count);
        Assert.Equal(0f, doc.Vertices[0].Position.X, 4);

        // Redo step 0 only
        Assert.True(undo.Redo());
        Assert.Equal(2, doc.Materials.Count);
        Assert.Equal(5f, doc.Vertices[0].Position.X, 4);

        // Redo step 1
        Assert.True(undo.Redo());
        Assert.Single(doc.Materials);
    }

    private static PmxDocument BuildTwoMaterialModel()
    {
        var doc = new PmxDocument();
        doc.Bones.Add(new PmxBone { Name = "センター", NameEnglish = "center", Position = new Vector3(0, 0, 0), ParentBoneIndex = -1 });
        doc.Bones.Add(new PmxBone { Name = "上半身", NameEnglish = "upper body", Position = new Vector3(0, 10, 0), ParentBoneIndex = 0 });
        doc.Bones.Add(new PmxBone { Name = "左腕", NameEnglish = "arm_L", Position = new Vector3(2, 12, 0), ParentBoneIndex = 1 });

        doc.Vertices =
        [
            new PmxVertex { Position = new Vector3(0, 0, 0), Normal = Vector3.UnitZ, WeightType = PmxWeightType.Bdef1, Bone0 = 1, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(1, 0, 0), Normal = Vector3.UnitZ, WeightType = PmxWeightType.Bdef1, Bone0 = 1, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(0, 1, 0), Normal = Vector3.UnitZ, WeightType = PmxWeightType.Bdef1, Bone0 = 1, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(2, 0, 0), Normal = Vector3.UnitZ, WeightType = PmxWeightType.Bdef1, Bone0 = 2, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(3, 0, 0), Normal = Vector3.UnitZ, WeightType = PmxWeightType.Bdef1, Bone0 = 2, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(2, 1, 0), Normal = Vector3.UnitZ, WeightType = PmxWeightType.Bdef1, Bone0 = 2, Weight0 = 1f, EdgeScale = 1f },
        ];
        doc.Indices = [0, 1, 2, 3, 4, 5];

        doc.Materials.Add(new PmxMaterial { Name = "Body", FaceVertexCount = 3 });
        doc.Materials.Add(new PmxMaterial { Name = "Jacket", FaceVertexCount = 3 });

        doc.Morphs.Add(new PmxMorph
        {
            Name = "Smile", Type = PmxMorphType.Vertex,
            VertexOffsets =
            [
                new PmxVertexMorphOffset { VertexIndex = 1, Offset = new Vector3(0, 0.2f, 0) },
                new PmxVertexMorphOffset { VertexIndex = 4, Offset = new Vector3(0, 0.5f, 0) }
            ]
        });

        doc.RigidBodies.Add(new PmxRigidBody { Name = "上半身剛体", BoneIndex = 1, Position = new Vector3(0, 10, 0), PhysicsMode = PmxRigidBodyPhysicsMode.FollowBone });
        doc.RigidBodies.Add(new PmxRigidBody { Name = "左腕剛体", BoneIndex = 2, Position = new Vector3(2, 12, 0), Mass = 1f, PhysicsMode = PmxRigidBodyPhysicsMode.Dynamic });
        doc.Joints.Add(new PmxJoint { Name = "左腕J", RigidBodyA = 0, RigidBodyB = 1, Position = new Vector3(1, 11, 0) });

        return doc;
    }
}
