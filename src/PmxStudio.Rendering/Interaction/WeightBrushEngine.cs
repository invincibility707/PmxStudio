using System.Numerics;
using PmxStudio.Core.Models;
using PmxStudio.Core.Tools;
using PmxStudio.Core.Undo;
using PmxStudio.Rendering.Camera;
using PmxStudio.Rendering.Picking;

namespace PmxStudio.Rendering.Interaction;

public enum WeightBrushMode
{
    Replace,
    Add,
    Subtract,
    Smooth,
    Normalize
}

public sealed class WeightBrushEngine
{
    public WeightBrushMode Mode { get; set; } = WeightBrushMode.Add;
    public bool UseW4Mode { get; set; } = true; // true = BDEF4 (W4), false = BDEF2 (W2)
    public float RadiusPixels { get; set; } = 48f;
    public float Strength { get; set; } = 0.35f;
    public float TargetWeight { get; set; } = 1.0f;
    public bool FrontFacingOnly { get; set; } = true;
    public bool MirrorX { get; set; }
    public int ActiveBoneIndex { get; set; } = 0;

    private readonly Dictionary<int, PmxVertex> _strokeBefore = [];
    private bool[] _visibleMask = [];
    private int _mirrorBoneIndex = -1;

    public bool IsStroking { get; private set; }

    public void BeginStroke(PmxDocument doc)
    {
        _strokeBefore.Clear();
        _visibleMask = SpatialPicker.BuildVisibleVertexMask(doc);
        _mirrorBoneIndex = FindMirrorBoneIndex(doc, ActiveBoneIndex);
        IsStroking = true;
    }

    public bool ApplyAt(
        PmxDocument doc,
        OrbitCamera camera,
        Vector2 cursorPos,
        float viewportW,
        float viewportH)
    {
        if (!IsStroking || (uint)ActiveBoneIndex >= (uint)doc.Bones.Count) return false;

        float r2 = RadiusPixels * RadiusPixels;
        Vector3 eye = camera.EyePosition;
        bool anyModified = false;

        // Gather affected vertices inside screen brush circle
        var affected = new List<(int Index, float Falloff)>();
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            if (i < _visibleMask.Length && !_visibleMask[i]) continue;
            ref readonly var v = ref doc.Vertices[i];
            if (FrontFacingOnly && Vector3.Dot(v.Normal, eye - v.Position) < -0.05f) continue;

            if (!camera.TryProjectToScreen(v.Position, viewportW, viewportH, out Vector2 sp, out _))
                continue;

            float d2 = Vector2.DistanceSquared(cursorPos, sp);
            if (d2 <= r2)
            {
                float normDist = MathF.Sqrt(d2) / MathF.Max(1f, RadiusPixels);
                float falloff = 1f - normDist * normDist * (3f - 2f * normDist); // smoothstep falloff
                affected.Add((i, falloff));
            }
        }

        if (affected.Count == 0) return false;

        // Precompute average weight for Smooth mode
        float avgWeight = 0f;
        if (Mode == WeightBrushMode.Smooth)
        {
            float sum = 0f;
            foreach (var (idx, _) in affected)
                sum += doc.Vertices[idx].GetWeightForBone(ActiveBoneIndex);
            avgWeight = sum / affected.Count;
        }

        foreach (var (idx, falloff) in affected)
        {
            if (!_strokeBefore.ContainsKey(idx))
                _strokeBefore[idx] = doc.Vertices[idx];

            ApplyWeightToVertex(ref doc.Vertices[idx], ActiveBoneIndex, falloff, avgWeight);
            anyModified = true;

            if (MirrorX && _mirrorBoneIndex >= 0)
            {
                int mirrorVert = FindMirrorVertex(doc, doc.Vertices[idx].Position);
                if (mirrorVert >= 0 && mirrorVert != idx)
                {
                    if (!_strokeBefore.ContainsKey(mirrorVert))
                        _strokeBefore[mirrorVert] = doc.Vertices[mirrorVert];
                    ApplyWeightToVertex(ref doc.Vertices[mirrorVert], _mirrorBoneIndex, falloff, avgWeight);
                }
            }
        }

        if (anyModified) doc.IsDirty = true;
        return anyModified;
    }

    public VertexDeltaCommand? EndStroke(PmxDocument doc)
    {
        IsStroking = false;
        if (_strokeBefore.Count == 0) return null;

        int[] indices = new int[_strokeBefore.Count];
        PmxVertex[] before = new PmxVertex[_strokeBefore.Count];
        PmxVertex[] after = new PmxVertex[_strokeBefore.Count];

        int k = 0;
        foreach (var (idx, orig) in _strokeBefore)
        {
            indices[k] = idx;
            before[k] = orig;
            after[k] = doc.Vertices[idx];
            k++;
        }
        _strokeBefore.Clear();

        string boneName = (uint)ActiveBoneIndex < (uint)doc.Bones.Count ? doc.Bones[ActiveBoneIndex].Name : $"#{ActiveBoneIndex}";
        return new VertexDeltaCommand(doc, $"权重绘制 ({Mode} · {boneName} · {indices.Length}点)", indices, before, after);
    }

    private void ApplyWeightToVertex(ref PmxVertex v, int boneIndex, float falloff, float smoothTarget)
    {
        float cur = v.GetWeightForBone(boneIndex);
        float eff = Strength * falloff;

        float next = Mode switch
        {
            WeightBrushMode.Replace => cur + (TargetWeight - cur) * eff,
            WeightBrushMode.Add => cur + TargetWeight * eff,
            WeightBrushMode.Subtract => cur - TargetWeight * eff,
            WeightBrushMode.Smooth => cur + (smoothTarget - cur) * eff,
            WeightBrushMode.Normalize => cur,
            _ => cur
        };

        next = Math.Clamp(next, 0f, 1f);

        if (Mode == WeightBrushMode.Normalize)
        {
            v.NormalizeWeights();
            return;
        }

        // Gather existing (bone, weight) pairs excluding target bone
        var pairs = new List<(int Bone, float Weight)>(4);
        int maxSlots = UseW4Mode ? 4 : 2;
        int curSlots = v.WeightType switch
        {
            PmxWeightType.Bdef1 => 1,
            PmxWeightType.Bdef2 or PmxWeightType.Sdef => 2,
            _ => 4
        };

        for (int s = 0; s < curSlots; s++)
        {
            int bi = v.GetBoneIndex(s);
            float bw = v.GetBoneWeight(s);
            if (bi >= 0 && bi != boneIndex && bw > 1e-5f)
                pairs.Add((bi, bw));
        }

        // Rescale remaining weights to sum to (1 - next)
        float remTarget = 1f - next;
        float remSum = 0f;
        foreach (var p in pairs) remSum += p.Weight;

        var finalList = new List<(int Bone, float Weight)>(4);
        if (next > 1e-4f)
            finalList.Add((boneIndex, next));

        if (remTarget > 1e-4f && pairs.Count > 0)
        {
            pairs.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            int keepOthers = Math.Min(pairs.Count, maxSlots - finalList.Count);
            float keptSum = 0f;
            for (int i = 0; i < keepOthers; i++) keptSum += pairs[i].Weight;
            if (keptSum > 1e-6f)
            {
                for (int i = 0; i < keepOthers; i++)
                    finalList.Add((pairs[i].Bone, pairs[i].Weight * (remTarget / keptSum)));
            }
        }

        if (finalList.Count == 0)
            finalList.Add((boneIndex, 1f));

        // Sort descending and pack back cleanly (preserving SDEF only if bone pair unchanged)
        finalList.Sort((a, b) => b.Weight.CompareTo(a.Weight));
        float total = finalList.Sum(p => p.Weight);

        v.Bone0 = v.Bone1 = v.Bone2 = v.Bone3 = -1;
        v.Weight0 = v.Weight1 = v.Weight2 = v.Weight3 = 0f;

        if (finalList.Count == 1)
        {
            v.WeightType = PmxWeightType.Bdef1;
            v.Bone0 = finalList[0].Bone;
            v.Weight0 = 1f;
        }
        else if (finalList.Count == 2)
        {
            if (v.WeightType != PmxWeightType.Sdef)
                v.WeightType = PmxWeightType.Bdef2;
            v.Bone0 = finalList[0].Bone; v.Weight0 = finalList[0].Weight / total;
            v.Bone1 = finalList[1].Bone; v.Weight1 = 1f - v.Weight0;
        }
        else
        {
            v.WeightType = PmxWeightType.Bdef4;
            for (int i = 0; i < Math.Min(4, finalList.Count); i++)
                v.SetBoneSlot(i, finalList[i].Bone, finalList[i].Weight / total);
        }
    }

    private static int FindMirrorBoneIndex(PmxDocument doc, int boneIndex)
    {
        if ((uint)boneIndex >= (uint)doc.Bones.Count) return -1;
        string mirrorName = ModelingOperations.MirrorSideName(doc.Bones[boneIndex].Name);
        for (int i = 0; i < doc.Bones.Count; i++)
        {
            if (doc.Bones[i].Name == mirrorName) return i;
        }
        return boneIndex;
    }

    private static int FindMirrorVertex(PmxDocument doc, Vector3 pos)
    {
        Vector3 target = new(-pos.X, pos.Y, pos.Z);
        int best = -1;
        float bestD2 = 0.04f; // within 0.2 MMD unit tolerance
        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            float d2 = Vector3.DistanceSquared(doc.Vertices[i].Position, target);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = i;
            }
        }
        return best;
    }
}
