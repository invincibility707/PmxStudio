using System.Numerics;
using PmxStudio.Core.Models;

namespace PmxStudio.Animation.Morph;

public struct MaterialMorphOverride
{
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

public sealed class MorphEvaluator
{
    private PmxDocument? _doc;
    private float[] _weights = [];
    private float[] _effectiveWeights = [];

    public Vector3[] VertexPositionDeltas { get; private set; } = [];
    public Vector4[] VertexUvDeltas { get; private set; } = [];
    public Vector3[] BoneTranslationDeltas { get; private set; } = [];
    public Quaternion[] BoneRotationDeltas { get; private set; } = [];
    public MaterialMorphOverride[] MaterialOverrides { get; private set; } = [];

    public bool VertexDeltasDirty { get; set; } = true;
    public bool IsDirty { get; set; } = true;

    public int MorphCount => _weights.Length;

    public void Bind(PmxDocument doc)
    {
        _doc = doc;
        _weights = new float[doc.Morphs.Count];
        _effectiveWeights = new float[doc.Morphs.Count];
        VertexPositionDeltas = new Vector3[doc.Vertices.Length];
        VertexUvDeltas = new Vector4[doc.Vertices.Length];
        BoneTranslationDeltas = new Vector3[doc.Bones.Count];
        BoneRotationDeltas = new Quaternion[doc.Bones.Count];
        MaterialOverrides = new MaterialMorphOverride[doc.Materials.Count];
        ResetAll();
    }

    public float GetWeight(int morphIndex) =>
        (uint)morphIndex < (uint)_weights.Length ? _weights[morphIndex] : 0f;

    public void SetWeight(int morphIndex, float weight)
    {
        if ((uint)morphIndex >= (uint)_weights.Length) return;
        if (MathF.Abs(_weights[morphIndex] - weight) < 1e-6f) return;
        _weights[morphIndex] = weight;
        IsDirty = true;
    }

    public void ResetAll()
    {
        Array.Clear(_weights);
        IsDirty = true;
        Evaluate();
    }

    public void Evaluate()
    {
        if (_doc == null || !IsDirty) return;

        Array.Clear(_effectiveWeights);
        Array.Clear(VertexPositionDeltas);
        Array.Clear(VertexUvDeltas);
        Array.Clear(BoneTranslationDeltas);
        Array.Fill(BoneRotationDeltas, Quaternion.Identity);

        // Initialize material overrides from base materials
        for (int i = 0; i < _doc.Materials.Count; i++)
        {
            var m = _doc.Materials[i];
            MaterialOverrides[i] = new MaterialMorphOverride
            {
                Diffuse = m.Diffuse,
                Specular = m.Specular,
                SpecularPower = m.SpecularPower,
                Ambient = m.Ambient,
                EdgeColor = m.EdgeColor,
                EdgeSize = m.EdgeSize,
                TextureTint = Vector4.One,
                SphereTint = Vector4.One,
                ToonTint = Vector4.One
            };
        }

        // Expand Group & Flip morphs recursively
        for (int i = 0; i < _weights.Length; i++)
        {
            float w = _weights[i];
            if (MathF.Abs(w) > 1e-6f)
                AccumulateMorphWeight(i, w, 0);
        }

        // Apply Multiply material morphs first, then Add material morphs (MMD spec order)
        bool anyMatMorph = false;
        for (int i = 0; i < _effectiveWeights.Length; i++)
        {
            float w = _effectiveWeights[i];
            if (MathF.Abs(w) <= 1e-6f) continue;

            var morph = _doc.Morphs[i];
            switch (morph.Type)
            {
                case PmxMorphType.Vertex:
                    foreach (var o in morph.VertexOffsets)
                    {
                        if ((uint)o.VertexIndex < (uint)VertexPositionDeltas.Length)
                            VertexPositionDeltas[o.VertexIndex] += o.Offset * w;
                    }
                    break;

                case PmxMorphType.Uv:
                    foreach (var o in morph.UvOffsets)
                    {
                        if ((uint)o.VertexIndex < (uint)VertexUvDeltas.Length)
                            VertexUvDeltas[o.VertexIndex] += o.Offset * w;
                    }
                    break;

                case PmxMorphType.Bone:
                    foreach (var o in morph.BoneOffsets)
                    {
                        if ((uint)o.BoneIndex < (uint)BoneTranslationDeltas.Length)
                        {
                            BoneTranslationDeltas[o.BoneIndex] += o.Translation * w;
                            Quaternion qDelta = MmdMath.ShortestSlerp(Quaternion.Identity, MmdMath.SafeNormalize(o.Rotation), w);
                            BoneRotationDeltas[o.BoneIndex] = MmdMath.SafeNormalize(BoneRotationDeltas[o.BoneIndex] * qDelta);
                        }
                    }
                    break;

                case PmxMorphType.Material:
                    anyMatMorph = true;
                    break;
            }
        }

        if (anyMatMorph)
        {
            // Pass 1: Multiply (Operation == 0)
            ApplyMaterialMorphPass(0);
            // Pass 2: Add (Operation == 1)
            ApplyMaterialMorphPass(1);
        }

        IsDirty = false;
        VertexDeltasDirty = true;
    }

    private void AccumulateMorphWeight(int morphIndex, float weight, int depth)
    {
        if (_doc == null || depth > 8 || (uint)morphIndex >= (uint)_doc.Morphs.Count) return;

        var morph = _doc.Morphs[morphIndex];
        if (morph.Type == PmxMorphType.Group)
        {
            foreach (var g in morph.GroupOffsets)
                AccumulateMorphWeight(g.MorphIndex, weight * g.Weight, depth + 1);
        }
        else if (morph.Type == PmxMorphType.Flip && morph.GroupOffsets.Count > 0)
        {
            float clamped = Math.Clamp(weight, 0f, 1f);
            int idx = Math.Clamp((int)MathF.Floor(clamped * morph.GroupOffsets.Count), 0, morph.GroupOffsets.Count - 1);
            var g = morph.GroupOffsets[idx];
            AccumulateMorphWeight(g.MorphIndex, g.Weight, depth + 1);
        }
        else
        {
            _effectiveWeights[morphIndex] += weight;
        }
    }

    private void ApplyMaterialMorphPass(byte operation)
    {
        if (_doc == null) return;
        for (int i = 0; i < _effectiveWeights.Length; i++)
        {
            float w = _effectiveWeights[i];
            if (MathF.Abs(w) <= 1e-6f) continue;
            var morph = _doc.Morphs[i];
            if (morph.Type != PmxMorphType.Material) continue;

            foreach (var o in morph.MaterialOffsets)
            {
                if (o.Operation != operation) continue;
                int start = o.MaterialIndex < 0 ? 0 : o.MaterialIndex;
                int end = o.MaterialIndex < 0 ? MaterialOverrides.Length : Math.Min(o.MaterialIndex + 1, MaterialOverrides.Length);

                for (int m = start; m < end; m++)
                {
                    ref var dst = ref MaterialOverrides[m];
                    if (operation == 0)
                    {
                        dst.Diffuse *= Vector4.Lerp(Vector4.One, o.Diffuse, w);
                        dst.Specular *= Vector3.Lerp(Vector3.One, o.Specular, w);
                        dst.SpecularPower *= 1f + (o.SpecularPower - 1f) * w;
                        dst.Ambient *= Vector3.Lerp(Vector3.One, o.Ambient, w);
                        dst.EdgeColor *= Vector4.Lerp(Vector4.One, o.EdgeColor, w);
                        dst.EdgeSize *= 1f + (o.EdgeSize - 1f) * w;
                        dst.TextureTint *= Vector4.Lerp(Vector4.One, o.TextureTint, w);
                        dst.SphereTint *= Vector4.Lerp(Vector4.One, o.SphereTint, w);
                        dst.ToonTint *= Vector4.Lerp(Vector4.One, o.ToonTint, w);
                    }
                    else
                    {
                        dst.Diffuse += o.Diffuse * w;
                        dst.Specular += o.Specular * w;
                        dst.SpecularPower += o.SpecularPower * w;
                        dst.Ambient += o.Ambient * w;
                        dst.EdgeColor += o.EdgeColor * w;
                        dst.EdgeSize += o.EdgeSize * w;
                        dst.TextureTint += o.TextureTint * w;
                        dst.SphereTint += o.SphereTint * w;
                        dst.ToonTint += o.ToonTint * w;
                    }
                }
            }
        }
    }
}
