using System.Numerics;
using System.Runtime.InteropServices;
using PmxStudio.Animation.Skeleton;
using PmxStudio.Core.Models;
using PmxStudio.Rendering.Textures;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace PmxStudio.Rendering.D3D;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuVertex
{
    public Vector3 Position;     // 0
    public Vector3 Normal;       // 12
    public Vector2 Uv;           // 24
    public Vector4 AddUv0;       // 32
    public int Bone0;            // 48
    public int Bone1;            // 52
    public int Bone2;            // 56
    public int Bone3;            // 60
    public float Weight0;        // 64
    public float Weight1;        // 68
    public float Weight2;        // 72
    public float Weight3;        // 76
    public Vector3 SdefC;        // 80
    public Vector3 SdefR0;       // 92
    public Vector3 SdefR1;       // 104
    public float EdgeScale;      // 116
    public uint WeightType;      // 120
    // Total: 124 bytes
}

public sealed class PmxGpuScene : IDisposable
{
    private readonly D3D11DeviceManager _dm;
    private GpuVertex[] _stagingVertices = [];
    private Vector4[] _stagingMorphPos = [];
    private Vector4[] _stagingMorphUv = [];
    private Matrix4x4[] _identityBones = [Matrix4x4.Identity];

    public PmxDocument? Document { get; private set; }
    public int VertexCount { get; private set; }
    public int IndexCount { get; private set; }
    public int BoneCount { get; private set; }
    public Vector3 BoundsCenter { get; private set; } = new(0f, 10f, 0f);
    public float BoundsRadius { get; private set; } = 12f;
    public string[] ResolvedTexturePaths { get; private set; } = [];

    public ID3D11Buffer? VertexBuffer { get; private set; }
    public ID3D11Buffer? IndexBuffer { get; private set; }
    public ID3D11Buffer? BoneMatrixBuffer { get; private set; }
    public ID3D11ShaderResourceView? BoneMatrixSrv { get; private set; }
    public ID3D11Buffer? MorphPosBuffer { get; private set; }
    public ID3D11ShaderResourceView? MorphPosSrv { get; private set; }
    public ID3D11Buffer? MorphUvBuffer { get; private set; }
    public ID3D11ShaderResourceView? MorphUvSrv { get; private set; }

    public PmxGpuScene(D3D11DeviceManager deviceManager)
    {
        _dm = deviceManager;
    }

    public void LoadDocument(PmxDocument doc, bool preloadTextures = true)
    {
        DisposeBuffers();
        Document = doc;
        VertexCount = doc.Vertices.Length;
        IndexCount = doc.Indices.Length;
        BoneCount = Math.Max(1, doc.Bones.Count);
        var bounds = doc.ComputeBounds();
        BoundsCenter = bounds.Center;
        BoundsRadius = bounds.Radius;

        // Resolve texture full paths once
        string baseDir = doc.BaseDirectory;
        ResolvedTexturePaths = new string[doc.Textures.Count];
        for (int i = 0; i < doc.Textures.Count; i++)
            ResolvedTexturePaths[i] = AsyncTextureManager.ResolvePath(baseDir, doc.Textures[i]);

        if (preloadTextures && doc.Textures.Count > 0)
            _dm.Textures.PreloadTextures(baseDir, doc.Textures);

        if (VertexCount > 0)
        {
            _stagingVertices = new GpuVertex[VertexCount];
            PackVertices(doc.Vertices, _stagingVertices);

            uint vbBytes = (uint)(VertexCount * Marshal.SizeOf<GpuVertex>());
            VertexBuffer = _dm.Device.CreateBuffer(new BufferDescription
            {
                ByteWidth = vbBytes,
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.VertexBuffer,
                CPUAccessFlags = CpuAccessFlags.Write
            });
            UploadDynamicBuffer(VertexBuffer, _stagingVertices.AsSpan());
        }

        if (IndexCount > 0)
        {
            unsafe
            {
                fixed (int* ptr = doc.Indices)
                {
                    IndexBuffer = _dm.Device.CreateBuffer(new BufferDescription
                    {
                        ByteWidth = (uint)(IndexCount * sizeof(int)),
                        Usage = ResourceUsage.Immutable,
                        BindFlags = BindFlags.IndexBuffer
                    }, new SubresourceData((IntPtr)ptr));
                }
            }
        }

        // Bone matrix structured buffer
        _identityBones = new Matrix4x4[BoneCount];
        Array.Fill(_identityBones, Matrix4x4.Identity);
        (BoneMatrixBuffer, BoneMatrixSrv) = CreateDynamicStructuredBuffer<Matrix4x4>(BoneCount);
        UploadDynamicBuffer(BoneMatrixBuffer, _identityBones.AsSpan());

        // Morph delta structured buffers (minimum 1 element for valid SRV)
        int morphSlots = Math.Max(1, VertexCount);
        _stagingMorphPos = new Vector4[morphSlots];
        _stagingMorphUv = new Vector4[morphSlots];
        (MorphPosBuffer, MorphPosSrv) = CreateDynamicStructuredBuffer<Vector4>(morphSlots);
        (MorphUvBuffer, MorphUvSrv) = CreateDynamicStructuredBuffer<Vector4>(morphSlots);
        UploadDynamicBuffer(MorphPosBuffer, _stagingMorphPos.AsSpan());
        UploadDynamicBuffer(MorphUvBuffer, _stagingMorphUv.AsSpan());
    }

    public void RefreshVertices()
    {
        if (Document == null || VertexBuffer == null || Document.Vertices.Length != VertexCount)
        {
            if (Document != null) LoadDocument(Document, preloadTextures: false);
            return;
        }
        PackVertices(Document.Vertices, _stagingVertices);
        UploadDynamicBuffer(VertexBuffer, _stagingVertices.AsSpan());
        var bounds = Document.ComputeBounds();
        BoundsCenter = bounds.Center;
        BoundsRadius = bounds.Radius;
    }

    public void RefreshTexturePaths()
    {
        if (Document == null) return;
        string baseDir = Document.BaseDirectory;
        ResolvedTexturePaths = new string[Document.Textures.Count];
        for (int i = 0; i < Document.Textures.Count; i++)
            ResolvedTexturePaths[i] = AsyncTextureManager.ResolvePath(baseDir, Document.Textures[i]);
        _dm.Textures.PreloadTextures(baseDir, Document.Textures);
    }

    public void UploadAnimationState(AnimationEngine anim)
    {
        if (Document == null) return;

        if (BoneMatrixBuffer != null)
        {
            var skin = anim.SkinningMatrices;
            if (skin.Length == BoneCount)
                UploadDynamicBuffer(BoneMatrixBuffer, skin.AsSpan());
            else if (skin.Length > 0 && skin.Length < BoneCount)
                UploadDynamicBuffer(BoneMatrixBuffer, skin.AsSpan());
            else
                UploadDynamicBuffer(BoneMatrixBuffer, _identityBones.AsSpan());
        }

        if (anim.Morphs.VertexDeltasDirty && MorphPosBuffer != null && MorphUvBuffer != null)
        {
            var posD = anim.Morphs.VertexPositionDeltas;
            var uvD = anim.Morphs.VertexUvDeltas;
            int n = Math.Min(_stagingMorphPos.Length, posD.Length);
            for (int i = 0; i < n; i++)
            {
                Vector3 p = posD[i];
                _stagingMorphPos[i] = new Vector4(p.X, p.Y, p.Z, 0f);
                _stagingMorphUv[i] = i < uvD.Length ? uvD[i] : Vector4.Zero;
            }
            UploadDynamicBuffer(MorphPosBuffer, _stagingMorphPos.AsSpan());
            UploadDynamicBuffer(MorphUvBuffer, _stagingMorphUv.AsSpan());
            anim.Morphs.VertexDeltasDirty = false;
        }
    }

    private (ID3D11Buffer, ID3D11ShaderResourceView) CreateDynamicStructuredBuffer<T>(int count) where T : unmanaged
    {
        int stride = Marshal.SizeOf<T>();
        var buf = _dm.Device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)(count * stride),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.BufferStructured,
            StructureByteStride = (uint)stride
        });
        var srv = _dm.Device.CreateShaderResourceView(buf, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Buffer,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)count }
        });
        return (buf, srv);
    }

    private void UploadDynamicBuffer<T>(ID3D11Buffer buffer, ReadOnlySpan<T> data) where T : unmanaged
    {
        if (data.IsEmpty) return;
        var mapped = _dm.Context.Map(buffer, MapMode.WriteDiscard);
        try
        {
            unsafe
            {
                var dst = new Span<T>((void*)mapped.DataPointer, data.Length);
                data.CopyTo(dst);
            }
        }
        finally
        {
            _dm.Context.Unmap(buffer, 0);
        }
    }

    private static void PackVertices(PmxVertex[] src, GpuVertex[] dst)
    {
        for (int i = 0; i < src.Length; i++)
        {
            ref readonly var v = ref src[i];
            dst[i] = new GpuVertex
            {
                Position = v.Position,
                Normal = v.Normal,
                Uv = v.Uv,
                AddUv0 = v.AddUv0,
                Bone0 = v.Bone0,
                Bone1 = v.Bone1,
                Bone2 = v.Bone2,
                Bone3 = v.Bone3,
                Weight0 = v.Weight0,
                Weight1 = v.Weight1,
                Weight2 = v.Weight2,
                Weight3 = v.Weight3,
                SdefC = v.SdefC,
                SdefR0 = v.SdefR0,
                SdefR1 = v.SdefR1,
                EdgeScale = v.EdgeScale,
                WeightType = (uint)v.WeightType
            };
        }
    }

    private void DisposeBuffers()
    {
        MorphUvSrv?.Dispose();
        MorphUvBuffer?.Dispose();
        MorphPosSrv?.Dispose();
        MorphPosBuffer?.Dispose();
        BoneMatrixSrv?.Dispose();
        BoneMatrixBuffer?.Dispose();
        IndexBuffer?.Dispose();
        VertexBuffer?.Dispose();

        MorphUvSrv = null; MorphUvBuffer = null;
        MorphPosSrv = null; MorphPosBuffer = null;
        BoneMatrixSrv = null; BoneMatrixBuffer = null;
        IndexBuffer = null; VertexBuffer = null;
    }

    public void Dispose() => DisposeBuffers();
}
