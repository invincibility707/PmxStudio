using System.Numerics;
using PmxStudio.Animation.Morph;
using PmxStudio.Animation.Physics;
using PmxStudio.Animation.Vmd;
using PmxStudio.Core.IO;
using PmxStudio.Core.Models;

namespace PmxStudio.Animation.Skeleton;

public sealed class AnimationEngine
{
    private PmxDocument? _doc;
    private int[] _prePhysicsOrder = [];
    private int[] _postPhysicsOrder = [];
    private Matrix4x4[] _inverseBindPose = [];
    private Matrix4x4[] _restBoneWorld = [];

    private Vector3[] _vmdTranslations = [];
    private Quaternion[] _vmdRotations = [];
    private Vector3[] _userTranslations = [];
    private Quaternion[] _userRotations = [];
    private Vector3[] _localTranslations = [];
    private Quaternion[] _localRotations = [];
    private Quaternion[] _ikRotations = [];

    public Matrix4x4[] BoneWorldMatrices { get; private set; } = [];
    public Matrix4x4[] SkinningMatrices { get; private set; } = [];

    public MorphEvaluator Morphs { get; } = new();
    public VmdPlayer Vmd { get; } = new();
    public PmxPhysicsWorld Physics { get; } = new();

    public bool TransformModeActive { get; set; }
    public bool EnableIk { get; set; } = true;

    public void Bind(PmxDocument doc)
    {
        _doc = doc;
        int n = doc.Bones.Count;

        _inverseBindPose = new Matrix4x4[n];
        _restBoneWorld = new Matrix4x4[n];
        BoneWorldMatrices = new Matrix4x4[n];
        SkinningMatrices = new Matrix4x4[n];

        _vmdTranslations = new Vector3[n];
        _vmdRotations = new Quaternion[n];
        _userTranslations = new Vector3[n];
        _userRotations = new Quaternion[n];
        _localTranslations = new Vector3[n];
        _localRotations = new Quaternion[n];
        _ikRotations = new Quaternion[n];

        var pre = new List<int>(n);
        var post = new List<int>(n);

        for (int i = 0; i < n; i++)
        {
            var b = doc.Bones[i];
            _restBoneWorld[i] = Matrix4x4.CreateTranslation(b.Position);
            _inverseBindPose[i] = Matrix4x4.CreateTranslation(-b.Position);
            BoneWorldMatrices[i] = _restBoneWorld[i];
            SkinningMatrices[i] = Matrix4x4.Identity;

            if ((b.Flags & PmxBoneFlags.AfterPhysics) != 0) post.Add(i);
            else pre.Add(i);
        }

        // MMD deform order: sort by DeformHierarchy ascending, preserving original bone index order for ties
        pre.Sort((a, b) =>
        {
            int cmp = doc.Bones[a].DeformHierarchy.CompareTo(doc.Bones[b].DeformHierarchy);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });
        post.Sort((a, b) =>
        {
            int cmp = doc.Bones[a].DeformHierarchy.CompareTo(doc.Bones[b].DeformHierarchy);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        _prePhysicsOrder = [.. pre];
        _postPhysicsOrder = [.. post];

        Morphs.Bind(doc);
        Vmd.Bind(doc, null);
        Physics.Build(doc, _restBoneWorld);
        ResetPose();
    }

    public void LoadVmd(VmdMotion motion)
    {
        if (_doc == null) return;
        Vmd.Bind(_doc, motion);
        ResetPose(keepVmd: true);
        Update(0f);
    }

    public void ClearVmd()
    {
        if (_doc == null) return;
        Vmd.Bind(_doc, null);
        ResetPose();
    }

    public void ResetPose(bool keepVmd = false)
    {
        Array.Clear(_userTranslations);
        Array.Fill(_userRotations, Quaternion.Identity);
        Array.Clear(_vmdTranslations);
        Array.Fill(_vmdRotations, Quaternion.Identity);
        Array.Fill(_ikRotations, Quaternion.Identity);

        if (!keepVmd)
        {
            Vmd.CurrentFrame = 0f;
            Vmd.IsPlaying = false;
        }

        for (int i = 0; i < BoneWorldMatrices.Length; i++)
        {
            BoneWorldMatrices[i] = _restBoneWorld[i];
            SkinningMatrices[i] = Matrix4x4.Identity;
        }

        Physics.ResetToBones(BoneWorldMatrices);
    }

    public void ResetAll()
    {
        Morphs.ResetAll();
        ResetPose();
    }

    public void SetUserBoneTransform(int boneIndex, Vector3 translation, Quaternion rotation)
    {
        if ((uint)boneIndex >= (uint)_userTranslations.Length) return;
        _userTranslations[boneIndex] = translation;
        _userRotations[boneIndex] = MmdMath.SafeNormalize(rotation);
    }

    public (Vector3 Translation, Quaternion Rotation) GetUserBoneTransform(int boneIndex)
    {
        if ((uint)boneIndex >= (uint)_userTranslations.Length)
            return (Vector3.Zero, Quaternion.Identity);
        return (_userTranslations[boneIndex], _userRotations[boneIndex]);
    }

    public void Update(float deltaSeconds)
    {
        if (_doc == null) return;

        if (!TransformModeActive)
        {
            // Still allow live Morph preview even in normal edit mode!
            Morphs.Evaluate();
            for (int i = 0; i < SkinningMatrices.Length; i++)
            {
                BoneWorldMatrices[i] = _restBoneWorld[i];
                SkinningMatrices[i] = Matrix4x4.Identity;
            }
            return;
        }

        // 1. Advance & sample VMD motion
        Array.Clear(_vmdTranslations);
        Array.Fill(_vmdRotations, Quaternion.Identity);
        if (Vmd.Motion != null)
        {
            Vmd.Advance(deltaSeconds);
            Vmd.Sample(_vmdTranslations, _vmdRotations, (mi, w) => Morphs.SetWeight(mi, w));
        }

        // 2. Evaluate all morphs
        Morphs.Evaluate();

        // 3. Combine VMD + User Pose + Bone Morphs into base local transforms
        Array.Fill(_ikRotations, Quaternion.Identity);
        for (int i = 0; i < _doc.Bones.Count; i++)
        {
            _localTranslations[i] = _vmdTranslations[i] + _userTranslations[i] + Morphs.BoneTranslationDeltas[i];
            _localRotations[i] = MmdMath.SafeNormalize(
                _vmdRotations[i] * _userRotations[i] * Morphs.BoneRotationDeltas[i]);
        }

        // 4. Pre-physics bone deform hierarchy (FK + AppendParent + CCD-IK)
        EvaluateBonePass(_prePhysicsOrder);

        // 5. Physics step (when enabled)
        if (Physics.Enabled && deltaSeconds > 0f)
        {
            Physics.Step(deltaSeconds, BoneWorldMatrices);
        }

        // 6. Post-physics bone deform hierarchy
        EvaluateBonePass(_postPhysicsOrder);

        // 7. Compute GPU skinning matrices: InvBindPose * World
        for (int i = 0; i < SkinningMatrices.Length; i++)
        {
            SkinningMatrices[i] = _inverseBindPose[i] * BoneWorldMatrices[i];
        }
    }

    private void EvaluateBonePass(int[] order)
    {
        if (_doc == null) return;

        foreach (int idx in order)
        {
            UpdateSingleBoneWorld(idx);
            if (EnableIk && (_doc.Bones[idx].Flags & PmxBoneFlags.Ik) != 0)
            {
                SolveCcdIk(idx);
            }
        }
    }

    private void UpdateSingleBoneWorld(int idx)
    {
        var b = _doc!.Bones[idx];
        Vector3 trans = _localTranslations[idx];
        Quaternion rot = MmdMath.SafeNormalize(_localRotations[idx] * _ikRotations[idx]);

        // Append Parent (付与亲)
        bool appendRot = (b.Flags & PmxBoneFlags.AppendRotation) != 0;
        bool appendMove = (b.Flags & PmxBoneFlags.AppendMove) != 0;
        if ((appendRot || appendMove) && (uint)b.AppendParentIndex < (uint)_doc.Bones.Count && b.AppendParentIndex != idx)
        {
            int ap = b.AppendParentIndex;
            float ratio = b.AppendRatio;

            if (appendRot)
            {
                Quaternion srcRot = MmdMath.SafeNormalize(_localRotations[ap] * _ikRotations[ap]);
                Quaternion scaled = ratio >= 0f
                    ? MmdMath.ShortestSlerp(Quaternion.Identity, srcRot, Math.Min(1f, ratio))
                    : MmdMath.ShortestSlerp(Quaternion.Identity, Quaternion.Conjugate(srcRot), Math.Min(1f, -ratio));
                rot = MmdMath.SafeNormalize(rot * scaled);
            }

            if (appendMove)
            {
                trans += _localTranslations[ap] * ratio;
            }
        }

        Vector3 restOffset = b.Position;
        if ((uint)b.ParentBoneIndex < (uint)_doc.Bones.Count)
            restOffset -= _doc.Bones[b.ParentBoneIndex].Position;

        Matrix4x4 local = Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(restOffset + trans);
        BoneWorldMatrices[idx] = (uint)b.ParentBoneIndex < (uint)_doc.Bones.Count
            ? local * BoneWorldMatrices[b.ParentBoneIndex]
            : local;
    }

    private void SolveCcdIk(int ikBoneIndex)
    {
        var ikBone = _doc!.Bones[ikBoneIndex];
        int targetIdx = ikBone.IkTargetBoneIndex;
        if ((uint)targetIdx >= (uint)_doc.Bones.Count || ikBone.IkLinks.Count == 0)
            return;

        Vector3 ikGoal = BoneWorldMatrices[ikBoneIndex].Translation;
        int loops = Math.Clamp(ikBone.IkLoopCount, 1, 64);
        float maxAngle = MathF.Max(0.001f, ikBone.IkLimitAngle);

        for (int iter = 0; iter < loops; iter++)
        {
            Vector3 effectorPos = BoneWorldMatrices[targetIdx].Translation;
            if (Vector3.DistanceSquared(ikGoal, effectorPos) < 1e-6f)
                break;

            for (int l = 0; l < ikBone.IkLinks.Count; l++)
            {
                var link = ikBone.IkLinks[l];
                int linkIdx = link.BoneIndex;
                if ((uint)linkIdx >= (uint)_doc.Bones.Count) continue;

                Matrix4x4 linkWorld = BoneWorldMatrices[linkIdx];
                if (!Matrix4x4.Invert(linkWorld, out Matrix4x4 invLinkWorld))
                    continue;

                Vector3 localEffector = Vector3.Transform(BoneWorldMatrices[targetIdx].Translation, invLinkWorld);
                Vector3 localGoal = Vector3.Transform(ikGoal, invLinkWorld);

                float lenE = localEffector.Length();
                float lenG = localGoal.Length();
                if (lenE < 1e-5f || lenG < 1e-5f) continue;

                localEffector /= lenE;
                localGoal /= lenG;

                float dot = Math.Clamp(Vector3.Dot(localEffector, localGoal), -1f, 1f);
                float angle = MathF.Acos(dot);
                if (angle < 1e-5f) continue;
                angle = MathF.Min(angle, maxAngle);

                Vector3 axis = Vector3.Cross(localEffector, localGoal);
                if (axis.LengthSquared() < 1e-8f) continue;
                axis = Vector3.Normalize(axis);

                Quaternion delta = Quaternion.CreateFromAxisAngle(axis, angle);
                Quaternion combined = MmdMath.SafeNormalize(_ikRotations[linkIdx] * delta);

                if (link.HasAngleLimit)
                {
                    Vector3 lower = Vector3.Min(link.LowerLimit, link.UpperLimit);
                    Vector3 upper = Vector3.Max(link.LowerLimit, link.UpperLimit);

                    // Classic MMD knee / hinge optimization on first iteration
                    if (iter == 0 && MathF.Abs(lower.Y) < 1e-4f && MathF.Abs(upper.Y) < 1e-4f
                        && MathF.Abs(lower.Z) < 1e-4f && MathF.Abs(upper.Z) < 1e-4f)
                    {
                        Vector3 eulerInit = MmdMath.ExtractEulerZxy(combined);
                        eulerInit = Vector3.Clamp(eulerInit, lower, upper);
                        combined = MmdMath.CreateQuaternionFromEulerZxy(eulerInit);
                    }
                    else
                    {
                        Vector3 euler = MmdMath.ExtractEulerZxy(combined);
                        euler = Vector3.Clamp(euler, lower, upper);
                        combined = MmdMath.CreateQuaternionFromEulerZxy(euler);
                    }
                }

                _ikRotations[linkIdx] = combined;

                // Propagate updated link world transform down the IK chain to the effector
                for (int k = l; k >= 0; k--)
                {
                    int ci = ikBone.IkLinks[k].BoneIndex;
                    if ((uint)ci < (uint)_doc.Bones.Count)
                        UpdateSingleBoneWorld(ci);
                }
                UpdateSingleBoneWorld(targetIdx);
            }
        }
    }

    /// <summary>
    /// Bakes current skinned + morphed pose into a fresh vertex array (e.g., A-Pose -> T-Pose).
    /// </summary>
    public PmxVertex[] BakeCurrentPoseVertices()
    {
        if (_doc == null) return [];
        var result = new PmxVertex[_doc.Vertices.Length];
        var skin = SkinningMatrices;

        for (int i = 0; i < _doc.Vertices.Length; i++)
        {
            PmxVertex v = _doc.Vertices[i];
            Vector3 basePos = v.Position + Morphs.VertexPositionDeltas[i];
            Vector3 baseNrm = v.Normal;
            Vector2 baseUv = v.Uv + new Vector2(Morphs.VertexUvDeltas[i].X, Morphs.VertexUvDeltas[i].Y);

            Matrix4x4 m = ComputeVertexSkinMatrix(in v, skin);
            v.Position = Vector3.Transform(basePos, m);
            v.Normal = MmdMath.SafeNormalize(Vector3.TransformNormal(baseNrm, m), Vector3.UnitY);
            v.Uv = baseUv;
            result[i] = v;
        }

        return result;
    }

    private static Matrix4x4 ComputeVertexSkinMatrix(in PmxVertex v, Matrix4x4[] skin)
    {
        Matrix4x4 GetM(int b) => (uint)b < (uint)skin.Length ? skin[b] : Matrix4x4.Identity;

        switch (v.WeightType)
        {
            case PmxWeightType.Bdef1:
                return GetM(v.Bone0);
            case PmxWeightType.Bdef2:
            case PmxWeightType.Sdef:
                return GetM(v.Bone0) * v.Weight0 + GetM(v.Bone1) * (1f - v.Weight0);
            default:
                return GetM(v.Bone0) * v.Weight0
                     + GetM(v.Bone1) * v.Weight1
                     + GetM(v.Bone2) * v.Weight2
                     + GetM(v.Bone3) * v.Weight3;
        }
    }
}
