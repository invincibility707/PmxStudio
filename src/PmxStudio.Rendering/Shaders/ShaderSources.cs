namespace PmxStudio.Rendering.Shaders;

public static class ShaderSources
{
    public const string MmdMeshHlsl = """
#pragma pack_matrix(row_major)

cbuffer FrameCB : register(b0)
{
    float4x4 gView;
    float4x4 gProj;
    float4x4 gViewProj;
    float4x4 gLightViewProj;
    float4 gCameraPos;       // xyz = eye, w = orthoFactor
    float4 gLightDir;        // xyz = normalized dir toward light, w = shadowStrength
    float4 gLightColor;      // xyz = color, w = ambientBoost
    int4 gViewParams;        // x = renderMode, y = selectedBoneIndex, z = boneCount, w = enableSkinning
};

cbuffer MaterialCB : register(b1)
{
    float4 gDiffuse;
    float4 gSpecular;        // xyz = specular, w = specularPower
    float4 gAmbient;         // xyz = ambient, w = edgeSize
    float4 gEdgeColor;
    float4 gTextureTint;
    float4 gSphereTint;
    float4 gToonTint;
    int4 gMatFlags;          // x = hasTex, y = sphereMode (0..3), z = hasToon, w = selfShadow
};

Texture2D gMainTex : register(t0);
Texture2D gToonTex : register(t1);
Texture2D gSphereTex : register(t2);
Texture2D gShadowMap : register(t3);
StructuredBuffer<float4x4> gBoneMatrices : register(t4);
StructuredBuffer<float4> gMorphPosDeltas : register(t5);
StructuredBuffer<float4> gMorphUvDeltas : register(t6);

SamplerState gLinearWrap : register(s0);
SamplerState gToonClamp : register(s1);
SamplerComparisonState gShadowCmp : register(s2);

struct VSInput
{
    float3 Pos : POSITION;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float4 AddUv0 : TEXCOORD1;
    int4 BoneIndices : BLENDINDICES;
    float4 BoneWeights : BLENDWEIGHT;
    float3 SdefC : TEXCOORD2;
    float3 SdefR0 : TEXCOORD3;
    float3 SdefR1 : TEXCOORD4;
    float EdgeScale : TEXCOORD5;
    uint WeightType : TEXCOORD6;
    uint VertexId : SV_VertexID;
};

struct VSOutput
{
    float4 PosH : SV_POSITION;
    float3 PosW : TEXCOORD0;
    float3 NormalW : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float2 SubUv : TEXCOORD3;
    float4 ShadowPos : TEXCOORD4;
    float SelectedBoneWeight : TEXCOORD5;
    uint WeightType : TEXCOORD6;
};

float4x4 FetchBone(int idx)
{
    if (idx < 0 || idx >= gViewParams.z)
    {
        return float4x4(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            0, 0, 0, 1);
    }
    return gBoneMatrices[idx];
}

float4 MatToQuat(float3x3 m)
{
    float trace = m[0][0] + m[1][1] + m[2][2];
    float4 q;
    if (trace > 0.0)
    {
        float s = sqrt(trace + 1.0) * 2.0;
        q.w = 0.25 * s;
        q.x = (m[1][2] - m[2][1]) / s;
        q.y = (m[2][0] - m[0][2]) / s;
        q.z = (m[0][1] - m[1][0]) / s;
    }
    else if (m[0][0] > m[1][1] && m[0][0] > m[2][2])
    {
        float s = sqrt(1.0 + m[0][0] - m[1][1] - m[2][2]) * 2.0;
        q.w = (m[1][2] - m[2][1]) / s;
        q.x = 0.25 * s;
        q.y = (m[0][1] + m[1][0]) / s;
        q.z = (m[0][2] + m[2][0]) / s;
    }
    else if (m[1][1] > m[2][2])
    {
        float s = sqrt(1.0 + m[1][1] - m[0][0] - m[2][2]) * 2.0;
        q.w = (m[2][0] - m[0][2]) / s;
        q.x = (m[0][1] + m[1][0]) / s;
        q.y = 0.25 * s;
        q.z = (m[1][2] + m[2][1]) / s;
    }
    else
    {
        float s = sqrt(1.0 + m[2][2] - m[0][0] - m[1][1]) * 2.0;
        q.w = (m[0][1] - m[1][0]) / s;
        q.x = (m[0][2] + m[2][0]) / s;
        q.y = (m[1][2] + m[2][1]) / s;
        q.z = 0.25 * s;
    }
    return normalize(q);
}

float3 RotateByQuat(float3 v, float4 q)
{
    float3 u = q.xyz;
    float s = q.w;
    return 2.0 * dot(u, v) * u + (s * s - dot(u, u)) * v + 2.0 * s * cross(u, v);
}

void ComputeSkinning(VSInput input, float3 basePos, float3 baseNrm, out float3 outPos, out float3 outNrm)
{
    if (gViewParams.w == 0 || gViewParams.z <= 0)
    {
        outPos = basePos;
        outNrm = normalize(baseNrm);
        return;
    }

    if (input.WeightType == 0) // BDEF1
    {
        float4x4 m = FetchBone(input.BoneIndices.x);
        outPos = mul(float4(basePos, 1.0), m).xyz;
        outNrm = normalize(mul(baseNrm, (float3x3)m));
        return;
    }

    if (input.WeightType == 3) // SDEF spherical skinning
    {
        float w0 = saturate(input.BoneWeights.x);
        float w1 = 1.0 - w0;
        float4x4 m0 = FetchBone(input.BoneIndices.x);
        float4x4 m1 = FetchBone(input.BoneIndices.y);

        float4 q0 = MatToQuat((float3x3)m0);
        float4 q1 = MatToQuat((float3x3)m1);
        if (dot(q0, q1) < 0.0) q1 = -q1;
        float4 qBlend = normalize(q0 * w0 + q1 * w1);

        float3 c0 = mul(float4(input.SdefC, 1.0), m0).xyz;
        float3 c1 = mul(float4(input.SdefC, 1.0), m1).xyz;
        float3 r0 = mul(float4(input.SdefR0, 1.0), m0).xyz;
        float3 r1 = mul(float4(input.SdefR1, 1.0), m1).xyz;
        float3 center = (c0 * w0 + c1 * w1) * 0.5 + (r0 * w0 + r1 * w1) * 0.5;

        outPos = RotateByQuat(basePos - input.SdefC, qBlend) + center;
        outNrm = normalize(RotateByQuat(baseNrm, qBlend));
        return;
    }

    if (input.WeightType == 1) // BDEF2
    {
        float w0 = input.BoneWeights.x;
        float w1 = 1.0 - w0;
        float4x4 m = FetchBone(input.BoneIndices.x) * w0 + FetchBone(input.BoneIndices.y) * w1;
        outPos = mul(float4(basePos, 1.0), m).xyz;
        outNrm = normalize(mul(baseNrm, (float3x3)m));
        return;
    }

    // BDEF4 / QDEF
    float4x4 m4 =
        FetchBone(input.BoneIndices.x) * input.BoneWeights.x +
        FetchBone(input.BoneIndices.y) * input.BoneWeights.y +
        FetchBone(input.BoneIndices.z) * input.BoneWeights.z +
        FetchBone(input.BoneIndices.w) * input.BoneWeights.w;
    outPos = mul(float4(basePos, 1.0), m4).xyz;
    outNrm = normalize(mul(baseNrm, (float3x3)m4));
}

float ComputeSelectedBoneWeight(VSInput input)
{
    int target = gViewParams.y;
    if (target < 0) return 0.0;
    float sum = 0.0;
    if (input.BoneIndices.x == target) sum += input.BoneWeights.x;
    if (input.WeightType >= 1 && input.BoneIndices.y == target) sum += input.BoneWeights.y;
    if ((input.WeightType == 2 || input.WeightType == 4) && input.BoneIndices.z == target) sum += input.BoneWeights.z;
    if ((input.WeightType == 2 || input.WeightType == 4) && input.BoneIndices.w == target) sum += input.BoneWeights.w;
    return saturate(sum);
}

VSOutput VS_Main(VSInput input)
{
    VSOutput o;
    float3 morphPos = gMorphPosDeltas[input.VertexId].xyz;
    float4 morphUv = gMorphUvDeltas[input.VertexId];

    float3 posW, nrmW;
    ComputeSkinning(input, input.Pos + morphPos, input.Normal, posW, nrmW);

    o.PosW = posW;
    o.PosH = mul(float4(posW, 1.0), gViewProj);
    o.NormalW = nrmW;
    o.Uv = input.Uv + morphUv.xy;
    o.SubUv = input.AddUv0.xy;
    o.ShadowPos = mul(float4(posW, 1.0), gLightViewProj);
    o.SelectedBoneWeight = ComputeSelectedBoneWeight(input);
    o.WeightType = input.WeightType;
    return o;
}

float4 VS_Shadow(VSInput input) : SV_POSITION
{
    float3 morphPos = gMorphPosDeltas[input.VertexId].xyz;
    float3 posW, nrmW;
    ComputeSkinning(input, input.Pos + morphPos, input.Normal, posW, nrmW);
    return mul(float4(posW, 1.0), gLightViewProj);
}

struct EdgeVSOut
{
    float4 PosH : SV_POSITION;
};

EdgeVSOut VS_Edge(VSInput input)
{
    EdgeVSOut o;
    float3 morphPos = gMorphPosDeltas[input.VertexId].xyz;
    float3 posW, nrmW;
    ComputeSkinning(input, input.Pos + morphPos, input.Normal, posW, nrmW);

    float camDist = max(2.0, length(gCameraPos.xyz - posW));
    float thickness = gAmbient.w * input.EdgeScale * camDist * 0.00105;
    posW += nrmW * thickness;
    o.PosH = mul(float4(posW, 1.0), gViewProj);
    return o;
}

float3 WeightHeatmapColor(float w)
{
    if (w <= 0.001) return float3(0.18, 0.20, 0.24);
    if (w < 0.25) return lerp(float3(0.10, 0.35, 0.95), float3(0.05, 0.80, 0.85), w / 0.25);
    if (w < 0.50) return lerp(float3(0.05, 0.80, 0.85), float3(0.20, 0.90, 0.30), (w - 0.25) / 0.25);
    if (w < 0.75) return lerp(float3(0.20, 0.90, 0.30), float3(0.98, 0.85, 0.12), (w - 0.50) / 0.25);
    return lerp(float3(0.98, 0.85, 0.12), float3(0.96, 0.18, 0.15), (w - 0.75) / 0.25);
}

float SampleShadowPcf(float4 shadowPos)
{
    float3 proj = shadowPos.xyz / max(1e-5, shadowPos.w);
    float2 uv = float2(proj.x * 0.5 + 0.5, 0.5 - proj.y * 0.5);
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0 || proj.z <= 0.0 || proj.z >= 1.0)
        return 1.0;

    float bias = 0.0018;
    float texel = 1.0 / 2048.0;
    float sum = 0.0;
    [unroll]
    for (int dx = -1; dx <= 1; dx++)
    {
        [unroll]
        for (int dy = -1; dy <= 1; dy++)
        {
            sum += gShadowMap.SampleCmpLevelZero(gShadowCmp, uv + float2(dx, dy) * texel, proj.z - bias);
        }
    }
    return sum / 9.0;
}

float4 PS_Main(VSOutput input, bool isFrontFace : SV_IsFrontFace) : SV_TARGET
{
    float3 N = normalize(input.NormalW) * (isFrontFace ? 1.0 : -1.0);
    float3 L = normalize(gLightDir.xyz);
    float3 V = normalize(gCameraPos.xyz - input.PosW);
    int mode = gViewParams.x;

    // Debug visualization modes
    if (mode == 1) // Flat Studio Clay
    {
        float ndl = saturate(dot(N, L)) * 0.65 + 0.35;
        float rim = pow(1.0 - saturate(dot(N, V)), 3.0) * 0.15;
        return float4(float3(0.76, 0.78, 0.82) * ndl + rim, 1.0);
    }
    if (mode == 3) // Solid Wireframe base silhouette
    {
        return float4(0.14, 0.16, 0.20, 1.0);
    }
    if (mode == 4) // Normals RGB
    {
        return float4(N * 0.5 + 0.5, 1.0);
    }
    if (mode == 5) // Weight Heatmap
    {
        float ndl = saturate(dot(N, L)) * 0.45 + 0.55;
        float3 col = WeightHeatmapColor(input.SelectedBoneWeight) * ndl;
        return float4(col, 1.0);
    }
    if (mode == 6) // Weight Type
    {
        float ndl = saturate(dot(N, L)) * 0.45 + 0.55;
        float3 c = float3(0.2, 0.8, 0.9); // BDEF1
        if (input.WeightType == 1) c = float3(0.25, 0.88, 0.45); // BDEF2
        else if (input.WeightType == 2) c = float3(0.95, 0.62, 0.18); // BDEF4
        else if (input.WeightType == 3) c = float3(0.92, 0.28, 0.85); // SDEF
        else if (input.WeightType == 4) c = float3(0.98, 0.86, 0.22); // QDEF
        return float4(c * ndl, 1.0);
    }
    if (mode == 7) // UV Checker
    {
        float2 cell = floor(input.Uv * 16.0);
        float chk = fmod(abs(cell.x + cell.y), 2.0);
        float3 c = lerp(float3(0.22, 0.25, 0.30), float3(0.84, 0.86, 0.90), chk);
        float ndl = saturate(dot(N, L)) * 0.4 + 0.6;
        return float4(c * ndl, 1.0);
    }

    // Standard MMD Shading (Mode 0 & Mode 2 Wireframe Overlay)
    float4 texColor = float4(1.0, 1.0, 1.0, 1.0);
    if (gMatFlags.x != 0)
    {
        texColor = gMainTex.Sample(gLinearWrap, input.Uv) * gTextureTint;
    }

    float alpha = saturate(gDiffuse.a * texColor.a);
    if (alpha < 0.004) discard;

    // Balanced MMD Diffuse + Ambient + gentle hemisphere relief so bright/untextured surfaces stay sculpted
    float ndlRaw = dot(N, L);
    float halfLambert = saturate(ndlRaw * 0.5 + 0.5);
    float3 litDiffuse = gDiffuse.rgb * gLightColor.rgb * (0.48 + 0.30 * halfLambert);
    float3 baseColor = saturate(litDiffuse + gAmbient.rgb * (gLightColor.w * 0.56));
    float3 color = baseColor * texColor.rgb;

    // Sphere Map (View-space normal projection)
    if (gMatFlags.y == 1 || gMatFlags.y == 2)
    {
        float3 nView = normalize(mul(N, (float3x3)gView));
        float2 sphereUv = float2(nView.x * 0.5 + 0.5, 0.5 - nView.y * 0.5);
        float4 sph = gSphereTex.Sample(gLinearWrap, sphereUv) * gSphereTint;
        if (gMatFlags.y == 1) color *= sph.rgb;
        else color += sph.rgb;
    }
    else if (gMatFlags.y == 3)
    {
        float4 subTex = gSphereTex.Sample(gLinearWrap, input.SubUv) * gSphereTint;
        color *= subTex.rgb;
    }

    // Toon Ramp & Directional Shadow (only cast self-shadow on front-lit faces to avoid thin double-sided dark patches)
    float toonCoord = saturate(1.0 - halfLambert);
    if (isFrontFace && gMatFlags.w != 0 && gLightDir.w > 0.01 && ndlRaw > 0.05)
    {
        float shadow = SampleShadowPcf(input.ShadowPos);
        float frontFade = smoothstep(0.05, 0.28, ndlRaw);
        toonCoord = max(toonCoord, (1.0 - shadow) * gLightDir.w * frontFade);
    }

    if (gMatFlags.z != 0)
    {
        float3 toonCol = gToonTex.Sample(gToonClamp, float2(0.5, toonCoord)).rgb * gToonTint.rgb;
        color *= lerp(float3(1.0, 1.0, 1.0), toonCol, 0.88);
    }
    else
    {
        color *= (0.74 + 0.26 * halfLambert);
    }

    // Specular highlight
    if (gSpecular.w > 0.01 && dot(gSpecular.rgb, gSpecular.rgb) > 1e-5)
    {
        float3 H = normalize(L + V);
        float spec = pow(saturate(dot(N, H)), max(1.0, gSpecular.w));
        color += gSpecular.rgb * spec * gLightColor.rgb * 0.75;
    }

    return float4(saturate(color), alpha);
}

float4 PS_Edge() : SV_TARGET
{
    if (gEdgeColor.a < 0.01) discard;
    return gEdgeColor;
}

float4 PS_Wireframe() : SV_TARGET
{
    return float4(0.18, 0.76, 0.98, 0.65);
}
""";

    public const string OverlayHlsl = """
#pragma pack_matrix(row_major)

cbuffer OverlayCB : register(b0)
{
    float4x4 gViewProj;
    float4 gViewportSize; // xy = width, height
};

struct Overlay3DIn
{
    float3 Pos : POSITION;
    float4 Color : COLOR;
};

struct Overlay3DOut
{
    float4 PosH : SV_POSITION;
    float4 Color : COLOR;
};

Overlay3DOut VS_Overlay3D(Overlay3DIn input)
{
    Overlay3DOut o;
    o.PosH = mul(float4(input.Pos, 1.0), gViewProj);
    o.Color = input.Color;
    return o;
}

Overlay3DOut VS_Overlay2D(Overlay3DIn input)
{
    Overlay3DOut o;
    float nx = (input.Pos.x / max(1.0, gViewportSize.x)) * 2.0 - 1.0;
    float ny = 1.0 - (input.Pos.y / max(1.0, gViewportSize.y)) * 2.0;
    o.PosH = float4(nx, ny, 0.0, 1.0);
    o.Color = input.Color;
    return o;
}

float4 PS_Overlay(Overlay3DOut input) : SV_TARGET
{
    return input.Color;
}
""";
}
