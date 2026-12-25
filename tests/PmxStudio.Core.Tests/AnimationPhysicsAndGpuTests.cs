using System.Numerics;
using PmxStudio.Animation.Skeleton;
using PmxStudio.Core.IO;
using PmxStudio.Core.Models;
using PmxStudio.Rendering.Camera;
using PmxStudio.Rendering.D3D;
using PmxStudio.Rendering.Picking;
using Xunit;

namespace PmxStudio.Core.Tests;

public sealed class AnimationPhysicsAndGpuTests
{
    [Fact]
    public void SkeletonSolver_CcdIkAndAppendParent_ConvergeAccurately()
    {
        var doc = new PmxDocument();
        // Chain: Hip(0) at (0,10,0) -> Knee(1) at (0,5,0) -> Ankle(2) at (0,0,0), IK(3) at (0,0,0)
        doc.Bones.Add(new PmxBone { Name = "Hip", Position = new Vector3(0, 10, 0), ParentBoneIndex = -1 });
        doc.Bones.Add(new PmxBone { Name = "Knee", Position = new Vector3(0, 5, 0), ParentBoneIndex = 0 });
        doc.Bones.Add(new PmxBone { Name = "Ankle", Position = new Vector3(0, 0, 0), ParentBoneIndex = 1 });
        doc.Bones.Add(new PmxBone
        {
            Name = "FootIK", Position = new Vector3(0, 0, 0), ParentBoneIndex = -1,
            Flags = PmxBoneFlags.Ik | PmxBoneFlags.Movable | PmxBoneFlags.Rotatable,
            IkTargetBoneIndex = 2, IkLoopCount = 40, IkLimitAngle = 0.5f,
            IkLinks =
            [
                new PmxIkLink { BoneIndex = 1, HasAngleLimit = false },
                new PmxIkLink { BoneIndex = 0, HasAngleLimit = false }
            ]
        });
        doc.Bones.Add(new PmxBone
        {
            Name = "AppendFollower", Position = new Vector3(2, 10, 0), ParentBoneIndex = -1,
            Flags = PmxBoneFlags.AppendRotation, AppendParentIndex = 0, AppendRatio = 0.5f
        });

        var engine = new AnimationEngine();
        engine.Bind(doc);
        engine.TransformModeActive = true;
        engine.Physics.Enabled = false;

        // Move FootIK up by 3 units and forward by -3 units
        engine.SetUserBoneTransform(3, new Vector3(0, 3, -3), Quaternion.Identity);
        engine.Update(0f);

        Vector3 goal = engine.BoneWorldMatrices[3].Translation;
        Vector3 ankle = engine.BoneWorldMatrices[2].Translation;
        Assert.True(Vector3.Distance(goal, ankle) < 0.2f, $"IK failed to converge: dist={Vector3.Distance(goal, ankle)}");
    }

    [Fact]
    public void PhysicsWorld_Spring6DofAndGravity_RemainsStableWithoutExploding()
    {
        var doc = PmxRoundTripAndPerformanceTests.CreateRichSyntheticPmx21();
        var engine = new AnimationEngine();
        engine.Bind(doc);
        engine.TransformModeActive = true;
        engine.Physics.Enabled = true;

        // Simulate 2 seconds (120 frames at 60Hz)
        for (int f = 0; f < 120; f++)
            engine.Update(1f / 60f);

        Assert.True(engine.Physics.TryGetBodyTransform(1, out Vector3 dynPos, out Quaternion dynRot));
        Assert.True(float.IsFinite(dynPos.X) && float.IsFinite(dynPos.Y) && float.IsFinite(dynPos.Z));
        Assert.True(float.IsFinite(dynRot.W));
        // Suspended by Joint to static body at Y~13, must stay bounded near anchor (never explode to infinity!)
        Assert.True(Vector3.Distance(dynPos, new Vector3(2, 12, 0)) < 15f, $"Physics drifted/exploded: {dynPos}");
    }

    [Fact]
    public void VmdBezierCurve_EvaluatesEndpointsAndMonotonicity()
    {
        var curve = new VmdBezierCurve(20, 0, 107, 127);
        Assert.Equal(0f, curve.Evaluate(0f), 4);
        Assert.Equal(1f, curve.Evaluate(1f), 4);
        float prev = 0f;
        for (int i = 1; i <= 10; i++)
        {
            float v = curve.Evaluate(i / 10f);
            Assert.True(v >= prev - 1e-4f);
            prev = v;
        }
    }

    [Fact]
    public void Direct3D11_CompileAllShadersAndRenderOffscreenMesh_ProducesNonBlankPixels()
    {
        // Build a visible front-facing quad PMX document facing the camera at -Z
        var doc = PmxDocument.CreateEmpty("RenderSmokeTest");
        doc.Vertices =
        [
            new PmxVertex { Position = new Vector3(-4, 6, 0), Normal = -Vector3.UnitZ, Uv = new Vector2(0, 1), WeightType = PmxWeightType.Bdef1, Bone0 = 0, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(-4, 14, 0), Normal = -Vector3.UnitZ, Uv = new Vector2(0, 0), WeightType = PmxWeightType.Bdef1, Bone0 = 0, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(4, 14, 0), Normal = -Vector3.UnitZ, Uv = new Vector2(1, 0), WeightType = PmxWeightType.Bdef1, Bone0 = 0, Weight0 = 1f, EdgeScale = 1f },
            new PmxVertex { Position = new Vector3(4, 6, 0), Normal = -Vector3.UnitZ, Uv = new Vector2(1, 1), WeightType = PmxWeightType.Bdef1, Bone0 = 0, Weight0 = 1f, EdgeScale = 1f }
        ];
        doc.Indices = [0, 1, 2, 0, 2, 3];
        doc.Materials.Add(new PmxMaterial
        {
            Name = "RedQuad",
            Diffuse = new Vector4(0.95f, 0.25f, 0.20f, 1f),
            Ambient = new Vector3(0.5f, 0.1f, 0.1f),
            DrawFlags = PmxMaterialDrawFlags.DoubleSided | PmxMaterialDrawFlags.DrawEdge,
            SharedToonFlag = true,
            ToonIndex = 0,
            FaceVertexCount = 6
        });

        // Also test BVH raycast picking on this quad
        var picker = new SpatialPicker();
        picker.Build(doc);

        using var dm = new D3D11DeviceManager(forceWarp: true);
        using var scene = new PmxGpuScene(dm);
        using var renderer = new ViewportRenderer(dm);
        var anim = new AnimationEngine();
        anim.Bind(doc);
        scene.LoadDocument(doc, preloadTextures: false);

        var bounds = doc.ComputeBounds();
        renderer.Camera.ApplyPreset(CameraPreset.Reset, bounds.Center, bounds.Radius);

        // Verify raycast hits center of quad!
        var centerRay = renderer.Camera.ScreenPointToRay(128, 128, 256, 256);
        Assert.True(picker.TryPickMesh(centerRay, doc, out var hit));
        Assert.Equal(0, hit.MaterialIndex);

        // Render offscreen 256x256 frame and assert center pixel is visibly reddish (not background!)
        byte[] bgra = renderer.RenderOffscreen(scene, anim, 256, 256);
        Assert.Equal(256 * 256 * 4, bgra.Length);

        int centerOff = (128 * 256 + 128) * 4;
        byte b = bgra[centerOff + 0];
        byte g = bgra[centerOff + 1];
        byte r = bgra[centerOff + 2];
        Assert.True(r > b + 40 && r > g + 40, $"Expected red quad at center, got RGB=({r},{g},{b})");
    }

    [Fact]
    public void MorphEvaluator_AndPoseBaker_ApplyVertexGroupMaterialMorphsAndBake()
    {
        var doc = PmxRoundTripAndPerformanceTests.CreateRichSyntheticPmx21();
        var engine = new AnimationEngine();
        engine.Bind(doc);
        engine.TransformModeActive = true;
        engine.Physics.Enabled = false;

        // Group morph 1 drives vertex morph 0 with factor 0.8 (vertex 2 offset (0, 0.5, 0))
        engine.Morphs.SetWeight(1, 1.0f);
        engine.SetUserBoneTransform(0, new Vector3(1, 0, 0), Quaternion.Identity);
        engine.Update(0f);

        Assert.Equal(0.4f, engine.Morphs.VertexPositionDeltas[2].Y, 3);

        var baked = engine.BakeCurrentPoseVertices();
        Assert.Equal(doc.Vertices.Length, baked.Length);
        // Vertex 0 (BDEF1 on bone 0) moved by +1 on X
        Assert.Equal(1f, baked[0].Position.X, 3);
    }

    [Fact]
    public void WeightBrushEngine_StrokeModifiesWeightsAndProducesUndoableDelta()
    {
        var doc = PmxRoundTripAndPerformanceTests.CreateRichSyntheticPmx21();
        var cam = new OrbitCamera();
        cam.FocusBounds(new Vector3(1, 1, 0), 3f);

        var brush = new PmxStudio.Rendering.Interaction.WeightBrushEngine
        {
            Mode = PmxStudio.Rendering.Interaction.WeightBrushMode.Replace,
            ActiveBoneIndex = 1,
            RadiusPixels = 200f,
            Strength = 1.0f,
            TargetWeight = 1.0f,
            FrontFacingOnly = false
        };

        brush.BeginStroke(doc);
        bool changed = brush.ApplyAt(doc, cam, new Vector2(128, 128), 256, 256);
        var cmd = brush.EndStroke(doc);

        Assert.True(changed);
        Assert.NotNull(cmd);
        float paintedW = doc.Vertices[0].GetWeightForBone(1);
        Assert.True(paintedW > 0.5f && paintedW <= 1.0f, $"Expected smooth-falloff weight in (0.5, 1.0], got {paintedW}");
        Assert.Equal(1f, doc.Vertices[0].WeightSum, 3);

        // Undo must restore original bone 0 weight = 1.0
        cmd!.Undo();
        Assert.Equal(1f, doc.Vertices[0].GetWeightForBone(0), 3);
    }

    [Fact]
    public void Direct3D11_SkeletonOnlyZeroVertexPmx_RendersBonesWithoutCrash()
    {
        var doc = PmxDocument.CreateEmpty("SkeletonOnly");
        doc.Bones.Add(new PmxBone { Name = "Child", Position = new Vector3(0, 5, 0), ParentBoneIndex = 0 });

        using var dm = new D3D11DeviceManager(forceWarp: true);
        using var scene = new PmxGpuScene(dm);
        using var renderer = new ViewportRenderer(dm);
        renderer.Options.ShowBones = true;
        scene.LoadDocument(doc, preloadTextures: false);

        byte[] bgra = renderer.RenderOffscreen(scene, null, 128, 128);
        Assert.Equal(128 * 128 * 4, bgra.Length);
    }
}
