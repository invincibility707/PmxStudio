using System.Numerics;
using System.Runtime.InteropServices;
using PmxStudio.Animation;
using PmxStudio.Animation.Skeleton;
using PmxStudio.Core.Models;
using PmxStudio.Rendering.Camera;
using PmxStudio.Rendering.Interaction;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PmxStudio.Rendering.D3D;

public enum RenderMode
{
    MmdStandard = 0,
    FlatClay = 1,
    WireframeOverlay = 2,
    SolidWireframe = 3,
    Normals = 4,
    WeightHeatmap = 5,
    WeightType = 6,
    UvChecker = 7
}

public sealed class ViewportRenderOptions
{
    public RenderMode Mode { get; set; } = RenderMode.MmdStandard;
    public bool ShowGrid { get; set; } = true;
    public bool ShowEdges { get; set; } = true;
    public bool ShowShadows { get; set; } = true;
    public bool WireframeOverlay { get; set; }
    public bool ShowVertices { get; set; }
    public bool ShowNormals { get; set; }
    public bool ShowBones { get; set; } = true;
    public bool ShowRigidBodies { get; set; }
    public bool ShowJoints { get; set; }
    public bool ShowGizmo { get; set; } = true;
    public bool EnableVSync { get; set; } = true;
    public int SelectedBoneIndex { get; set; } = -1;
    public int SelectedRigidBodyIndex { get; set; } = -1;
    public int SelectedJointIndex { get; set; } = -1;
    public Vector3 LightDirection { get; set; } = Vector3.Normalize(new Vector3(-0.45f, 0.72f, -0.52f));
    public Vector4 ClearColor { get; set; } = new(0.11f, 0.125f, 0.155f, 1.0f);
}

public sealed class ViewportOverlayInput
{
    public HashSet<int>? SelectedVertices { get; set; }
    public TransformGizmo? Gizmo { get; set; }
    public bool ShowBoxSelect { get; set; }
    public Vector2 BoxStart { get; set; }
    public Vector2 BoxEnd { get; set; }
    public IReadOnlyList<Vector2>? LassoPoints { get; set; }
    public bool ShowBrushCursor { get; set; }
    public Vector2 BrushCursorPos { get; set; }
    public float BrushRadiusPx { get; set; } = 48f;
}

public sealed class ViewportRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FrameCB
    {
        public Matrix4x4 View;
        public Matrix4x4 Proj;
        public Matrix4x4 ViewProj;
        public Matrix4x4 LightViewProj;
        public Vector4 CameraPos;
        public Vector4 LightDir;
        public Vector4 LightColor;
        public int RenderMode;
        public int SelectedBoneIndex;
        public int BoneCount;
        public int EnableSkinning;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialCB
    {
        public Vector4 Diffuse;
        public Vector4 Specular;
        public Vector4 Ambient;
        public Vector4 EdgeColor;
        public Vector4 TextureTint;
        public Vector4 SphereTint;
        public Vector4 ToonTint;
        public int HasTex;
        public int SphereMode;
        public int HasToon;
        public int SelfShadow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OverlayCB
    {
        public Matrix4x4 ViewProj;
        public Vector4 ViewportSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OverlayVertex
    {
        public Vector3 Pos;
        public Vector4 Color;
        public OverlayVertex(Vector3 p, Vector4 c) { Pos = p; Color = c; }
    }

    private readonly D3D11DeviceManager _dm;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _msaaColor;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11Texture2D? _depthTex;
    private ID3D11DepthStencilView? _dsv;

    private readonly ID3D11Buffer _frameCb;
    private readonly ID3D11Buffer _materialCb;
    private readonly ID3D11Buffer _overlayCb;
    private ID3D11Buffer? _overlayVb;
    private int _overlayVbCapacity;

    private readonly List<OverlayVertex> _lineBatch3D = new(8192);
    private readonly List<OverlayVertex> _xrayLineBatch3D = new(4096);
    private readonly List<OverlayVertex> _lineBatch2D = new(512);

    public int Width { get; private set; } = 1;
    public int Height { get; private set; } = 1;
    public OrbitCamera Camera { get; } = new();
    public ViewportRenderOptions Options { get; } = new();

    public ViewportRenderer(D3D11DeviceManager deviceManager)
    {
        _dm = deviceManager;
        _frameCb = CreateConstantBuffer<FrameCB>();
        _materialCb = CreateConstantBuffer<MaterialCB>();
        _overlayCb = CreateConstantBuffer<OverlayCB>();
        EnsureOverlayBuffer(16384);
    }

    public void InitializeForHwnd(IntPtr hwnd, int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);

        var desc = new SwapChainDescription1
        {
            Width = (uint)Width,
            Height = (uint)Height,
            Format = Format.B8G8R8A8_UNorm,
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            SampleDescription = new SampleDescription(1, 0),
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore
        };

        _swapChain = _dm.DxgiFactory.CreateSwapChainForHwnd(_dm.Device, hwnd, desc);
        _dm.DxgiFactory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);
        CreateSizeDependentTargets();
    }

    public void Resize(int width, int height)
    {
        int nw = Math.Max(1, width);
        int nh = Math.Max(1, height);
        if (_swapChain == null || (nw == Width && nh == Height)) return;

        Width = nw;
        Height = nh;
        DisposeSizeDependentTargets();
        _dm.Context.OMSetRenderTargets((ID3D11RenderTargetView)null!, null);
        _swapChain.ResizeBuffers(2, (uint)Width, (uint)Height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        CreateSizeDependentTargets();
    }

    private void CreateSizeDependentTargets()
    {
        DisposeSizeDependentTargets();

        if (_dm.MsaaSampleCount > 1)
        {
            _msaaColor = _dm.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)Width,
                Height = (uint)Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(_dm.MsaaSampleCount, _dm.MsaaQuality),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget
            });
            _rtv = _dm.Device.CreateRenderTargetView(_msaaColor);
        }
        else if (_swapChain != null)
        {
            using var backBuf = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _rtv = _dm.Device.CreateRenderTargetView(backBuf);
        }

        _depthTex = _dm.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Width,
            Height = (uint)Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.D24_UNorm_S8_UInt,
            SampleDescription = new SampleDescription(_dm.MsaaSampleCount, _dm.MsaaQuality),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.DepthStencil
        });
        _dsv = _dm.Device.CreateDepthStencilView(_depthTex);
    }

    public void RenderFrame(PmxGpuScene scene, AnimationEngine? anim, ViewportOverlayInput? overlay = null)
    {
        if (_swapChain == null || _rtv == null || _dsv == null) return;

        _dm.Textures.ProcessPendingUploads(6);
        RenderInternal(scene, anim, overlay, _rtv, _dsv, Width, Height);

        if (_msaaColor != null)
        {
            using var backBuf = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _dm.Context.ResolveSubresource(backBuf, 0, _msaaColor, 0, Format.B8G8R8A8_UNorm);
        }

        _swapChain.Present(Options.EnableVSync ? 1u : 0u, PresentFlags.None);
    }

    /// <summary>
    /// Renders a single offscreen frame (used for PNG snapshot export and automated GPU smoke tests).
    /// </summary>
    public byte[] RenderOffscreen(PmxGpuScene scene, AnimationEngine? anim, int width, int height)
    {
        width = Math.Max(16, width);
        height = Math.Max(16, height);

        using var colorTex = _dm.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget
        });
        using var rtv = _dm.Device.CreateRenderTargetView(colorTex);

        using var depthTex = _dm.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.D24_UNorm_S8_UInt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.DepthStencil
        });
        using var dsv = _dm.Device.CreateDepthStencilView(depthTex);

        using var staging = _dm.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read
        });

        RenderInternal(scene, anim, null, rtv, dsv, width, height);
        _dm.Context.CopyResource(staging, colorTex);

        byte[] pixels = new byte[width * height * 4];
        var mapped = _dm.Context.Map(staging, 0, MapMode.Read);
        try
        {
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(mapped.DataPointer + y * (int)mapped.RowPitch, pixels, y * rowBytes, rowBytes);
            }
        }
        finally
        {
            _dm.Context.Unmap(staging, 0);
        }

        return pixels;
    }

    private void RenderInternal(
        PmxGpuScene scene,
        AnimationEngine? anim,
        ViewportOverlayInput? overlay,
        ID3D11RenderTargetView rtv,
        ID3D11DepthStencilView dsv,
        int vpWidth,
        int vpHeight)
    {
        var ctx = _dm.Context;
        var doc = scene.Document;

        if (anim != null)
            scene.UploadAnimationState(anim);

        float aspect = vpWidth / (float)Math.Max(1, vpHeight);
        Matrix4x4 view = Camera.GetViewMatrix();
        Matrix4x4 proj = Camera.GetProjectionMatrix(aspect);
        Matrix4x4 viewProj = view * proj;

        // Directional light shadow matrix covering cached model bounds (O(1) per frame!)
        Vector3 lightDir = MmdMath.SafeNormalize(Options.LightDirection, new Vector3(-0.4f, 0.7f, -0.5f));
        Vector3 focus = doc != null ? scene.BoundsCenter : new Vector3(0, 10, 0);
        float radius = doc != null ? MathF.Max(15f, scene.BoundsRadius * 1.4f) : 20f;
        Matrix4x4 lightView = MmdMath.CreateLookAtLH(focus + lightDir * radius * 2f, focus, Vector3.UnitY);
        Matrix4x4 lightProj = MmdMath.CreateOrthographicLH(radius * 2.4f, radius * 2.4f, 0.5f, radius * 5f);
        Matrix4x4 lightViewProj = lightView * lightProj;

        var frameCb = new FrameCB
        {
            View = view,
            Proj = proj,
            ViewProj = viewProj,
            LightViewProj = lightViewProj,
            CameraPos = new Vector4(Camera.EyePosition, Camera.IsOrthographic ? 1f : 0f),
            LightDir = new Vector4(lightDir, Options.ShowShadows ? 0.55f : 0f),
            LightColor = new Vector4(1.0f, 0.99f, 0.97f, 0.75f),
            RenderMode = (int)Options.Mode,
            SelectedBoneIndex = Options.SelectedBoneIndex,
            BoneCount = scene.BoneCount,
            EnableSkinning = anim != null && anim.TransformModeActive ? 1 : 0
        };
        UpdateConstantBuffer(_frameCb, in frameCb);

        // Pass 1: Shadow Map
        if (Options.ShowShadows && doc != null && scene.VertexBuffer != null && scene.IndexBuffer != null && Options.Mode is RenderMode.MmdStandard or RenderMode.WireframeOverlay)
        {
            ctx.PSSetShaderResource(3, null!);
            ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!, _dm.ShadowMapDsv);
            ctx.ClearDepthStencilView(_dm.ShadowMapDsv, DepthStencilClearFlags.Depth, 1.0f, 0);
            ctx.RSSetViewport(new Viewport(0, 0, D3D11DeviceManager.ShadowMapSize, D3D11DeviceManager.ShadowMapSize));
            ctx.RSSetState(_dm.ShadowRasterState);
            ctx.OMSetDepthStencilState(_dm.DepthDefaultState);

            BindMeshStreams(scene);
            ctx.VSSetShader(_dm.ShadowVs);
            ctx.PSSetShader(null);
            ctx.VSSetConstantBuffer(0, _frameCb);

            int offset = 0;
            foreach (var mat in doc.Materials)
            {
                if (mat.IsVisible && mat.FaceVertexCount > 0 && (mat.DrawFlags & PmxMaterialDrawFlags.SelfShadowMap) != 0 && mat.Diffuse.W > 0.1f)
                    ctx.DrawIndexed((uint)mat.FaceVertexCount, (uint)offset, 0);
                offset += mat.FaceVertexCount;
            }
        }

        // Pass 2: Main Viewport
        ctx.OMSetRenderTargets(rtv, dsv);
        ctx.ClearRenderTargetView(rtv, new Color4(Options.ClearColor.X, Options.ClearColor.Y, Options.ClearColor.Z, Options.ClearColor.W));
        ctx.ClearDepthStencilView(dsv, DepthStencilClearFlags.Depth | DepthStencilClearFlags.Stencil, 1.0f, 0);
        ctx.RSSetViewport(new Viewport(0, 0, vpWidth, vpHeight));

        // 2a. Ground Grid & World Axes (depth-tested)
        _lineBatch3D.Clear();
        _xrayLineBatch3D.Clear();
        if (Options.ShowGrid) AppendGroundGrid(_lineBatch3D);
        FlushOverlay3D(_lineBatch3D, viewProj, vpWidth, vpHeight, depthTest: true);
        _lineBatch3D.Clear();

        // 2b. PMX Mesh Materials in strict PMX draw order
        if (doc != null && scene.VertexBuffer != null && scene.IndexBuffer != null)
        {
            BindMeshStreams(scene);
            ctx.VSSetShader(_dm.MmdVs);
            ctx.PSSetShader(_dm.MmdPs);
            ctx.VSSetConstantBuffer(0, _frameCb);
            ctx.PSSetConstantBuffer(0, _frameCb);
            ctx.PSSetConstantBuffer(1, _materialCb);
            ctx.PSSetSampler(0, _dm.LinearWrapSampler);
            ctx.PSSetSampler(1, _dm.ToonClampSampler);
            ctx.PSSetSampler(2, _dm.ShadowCmpSampler);
            ctx.PSSetShaderResource(3, _dm.ShadowMapSrv);
            ctx.OMSetBlendState(_dm.AlphaBlendState);
            ctx.OMSetDepthStencilState(_dm.DepthDefaultState);

            var morphMats = anim?.Morphs.MaterialOverrides;
            int offset = 0;
            for (int m = 0; m < doc.Materials.Count; m++)
            {
                var mat = doc.Materials[m];
                if (!mat.IsVisible || mat.FaceVertexCount <= 0)
                {
                    offset += mat.FaceVertexCount;
                    continue;
                }

                var ov = morphMats != null && m < morphMats.Length ? morphMats[m] : default;
                bool useMorph = morphMats != null && m < morphMats.Length;

                Vector4 diffuse = useMorph ? ov.Diffuse : mat.Diffuse;
                if (diffuse.W < 0.004f)
                {
                    offset += mat.FaceVertexCount;
                    continue;
                }

                bool doubleSided = (mat.DrawFlags & PmxMaterialDrawFlags.DoubleSided) != 0 || diffuse.W < 0.99f;
                ctx.RSSetState(doubleSided ? _dm.CullNoneState : _dm.CullBackState);
                ctx.OMSetDepthStencilState(diffuse.W < 0.95f ? _dm.DepthReadOnlyState : _dm.DepthDefaultState);

                // Resolve Main / Toon / Sphere textures with safe per-mode fallbacks
                ID3D11ShaderResourceView mainSrv = _dm.Textures.WhiteSrv;
                bool hasTex = false;
                if ((uint)mat.TextureIndex < (uint)scene.ResolvedTexturePaths.Length)
                {
                    mainSrv = _dm.Textures.GetTextureOrFallback(scene.ResolvedTexturePaths[mat.TextureIndex], _dm.Textures.MissingTexSrv);
                    hasTex = true;
                }

                ID3D11ShaderResourceView toonSrv = _dm.Textures.WhiteSrv;
                bool hasToon = false;
                if (mat.SharedToonFlag && (uint)mat.ToonIndex < 10)
                {
                    toonSrv = _dm.Textures.SharedToonSrvs[mat.ToonIndex];
                    hasToon = true;
                }
                else if (!mat.SharedToonFlag && (uint)mat.ToonIndex < (uint)scene.ResolvedTexturePaths.Length)
                {
                    toonSrv = _dm.Textures.GetTextureOrFallback(scene.ResolvedTexturePaths[mat.ToonIndex], _dm.Textures.SharedToonSrvs[0]);
                    hasToon = true;
                }

                ID3D11ShaderResourceView sphereSrv = _dm.Textures.BlackSrv;
                int sphereMode = 0;
                if (mat.SphereMode != PmxSphereMode.None && (uint)mat.SphereTextureIndex < (uint)scene.ResolvedTexturePaths.Length)
                {
                    // Additive sphere missing on disk MUST fall back to BlackSrv (0,0,0), never WhiteSrv!
                    var sphFallback = mat.SphereMode == PmxSphereMode.Add ? _dm.Textures.BlackSrv : _dm.Textures.WhiteSrv;
                    sphereSrv = _dm.Textures.GetTextureOrFallback(scene.ResolvedTexturePaths[mat.SphereTextureIndex], sphFallback);
                    sphereMode = (int)mat.SphereMode;
                }

                var matCb = new MaterialCB
                {
                    Diffuse = diffuse,
                    Specular = new Vector4(useMorph ? ov.Specular : mat.Specular, useMorph ? ov.SpecularPower : mat.SpecularPower),
                    Ambient = new Vector4(useMorph ? ov.Ambient : mat.Ambient, useMorph ? ov.EdgeSize : mat.EdgeSize),
                    EdgeColor = useMorph ? ov.EdgeColor : mat.EdgeColor,
                    TextureTint = useMorph ? ov.TextureTint : Vector4.One,
                    SphereTint = useMorph ? ov.SphereTint : Vector4.One,
                    ToonTint = useMorph ? ov.ToonTint : Vector4.One,
                    HasTex = hasTex ? 1 : 0,
                    SphereMode = sphereMode,
                    HasToon = hasToon ? 1 : 0,
                    SelfShadow = (mat.DrawFlags & PmxMaterialDrawFlags.SelfShadow) != 0 ? 1 : 0
                };
                UpdateConstantBuffer(_materialCb, in matCb);

                ctx.PSSetShaderResource(0, mainSrv);
                ctx.PSSetShaderResource(1, toonSrv);
                ctx.PSSetShaderResource(2, sphereSrv);

                ctx.DrawIndexed((uint)mat.FaceVertexCount, (uint)offset, 0);
                offset += mat.FaceVertexCount;
            }

            // 2c. Edge Outline Pass
            if (Options.ShowEdges && Options.Mode is RenderMode.MmdStandard or RenderMode.WireframeOverlay)
            {
                ctx.OMSetDepthStencilState(_dm.DepthDefaultState);
                ctx.VSSetShader(_dm.EdgeVs);
                ctx.PSSetShader(_dm.EdgePs);
                ctx.VSSetConstantBuffer(1, _materialCb);
                ctx.RSSetState(_dm.CullFrontState);

                offset = 0;
                for (int m = 0; m < doc.Materials.Count; m++)
                {
                    var mat = doc.Materials[m];
                    float effAlpha = morphMats != null && m < morphMats.Length ? morphMats[m].Diffuse.W : mat.Diffuse.W;
                    if (mat.IsVisible && mat.FaceVertexCount > 0 &&
                        (mat.DrawFlags & PmxMaterialDrawFlags.DrawEdge) != 0 &&
                        mat.EdgeSize > 0.001f && mat.EdgeColor.W > 0.01f && effAlpha > 0.2f)
                    {
                        var edgeCb = new MaterialCB
                        {
                            Ambient = new Vector4(mat.Ambient, mat.EdgeSize),
                            EdgeColor = mat.EdgeColor
                        };
                        UpdateConstantBuffer(_materialCb, in edgeCb);
                        ctx.DrawIndexed((uint)mat.FaceVertexCount, (uint)offset, 0);
                    }
                    offset += mat.FaceVertexCount;
                }
            }

            // 2d. Wireframe Overlay Pass
            if (Options.WireframeOverlay || Options.Mode is RenderMode.WireframeOverlay or RenderMode.SolidWireframe)
            {
                ctx.VSSetShader(_dm.MmdVs);
                ctx.PSSetShader(_dm.WirePs);
                ctx.RSSetState(_dm.WireframeState);

                offset = 0;
                for (int m = 0; m < doc.Materials.Count; m++)
                {
                    var mat = doc.Materials[m];
                    if (mat.IsVisible && mat.FaceVertexCount > 0)
                        ctx.DrawIndexed((uint)mat.FaceVertexCount, (uint)offset, 0);
                    offset += mat.FaceVertexCount;
                }
            }
        }

        // 2e. 3D Debug & Editing Overlays (runs even for 0-vertex skeleton/rigidbody-only PMX files!)
        if (doc != null)
        {
            BuildSceneOverlays(doc, anim, overlay);
            FlushOverlay3D(_lineBatch3D, viewProj, vpWidth, vpHeight, depthTest: true);
            FlushOverlay3D(_xrayLineBatch3D, viewProj, vpWidth, vpHeight, depthTest: false);
        }

        // 2f. 2D Screen-space overlays (Box select, Lasso, Weight Brush ring)
        _lineBatch2D.Clear();
        BuildScreenOverlays(overlay);
        FlushOverlay2D(_lineBatch2D, vpWidth, vpHeight);
    }

    private void BindMeshStreams(PmxGpuScene scene)
    {
        var ctx = _dm.Context;
        ctx.IASetInputLayout(_dm.MmdInputLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.IASetVertexBuffer(0, scene.VertexBuffer!, (uint)Marshal.SizeOf<GpuVertex>());
        ctx.IASetIndexBuffer(scene.IndexBuffer!, Format.R32_UInt, 0);
        ctx.VSSetShaderResource(4, scene.BoneMatrixSrv);
        ctx.VSSetShaderResource(5, scene.MorphPosSrv);
        ctx.VSSetShaderResource(6, scene.MorphUvSrv);
    }

    private void BuildSceneOverlays(PmxDocument doc, AnimationEngine? anim, ViewportOverlayInput? overlay)
    {
        float camScale = MathF.Max(0.08f, Camera.Distance * 0.0045f);
        bool useAnim = anim != null && anim.TransformModeActive;

        // Vertices / Selected Vertices / Normals
        if (Options.ShowVertices || Options.ShowNormals || (overlay?.SelectedVertices?.Count > 0))
        {
            var sel = overlay?.SelectedVertices;
            int step = Math.Max(1, doc.Vertices.Length / 18000);

            if (Options.ShowVertices)
            {
                Vector4 vCol = new(0.32f, 0.72f, 1.0f, 0.75f);
                for (int i = 0; i < doc.Vertices.Length; i += step)
                {
                    if (sel != null && sel.Contains(i)) continue;
                    AppendCross(_lineBatch3D, doc.Vertices[i].Position, camScale * 0.45f, vCol);
                }
            }

            if (sel != null && sel.Count > 0)
            {
                Vector4 selCol = new(1.0f, 0.56f, 0.12f, 1.0f);
                int maxDraw = 25000;
                int drawn = 0;
                foreach (int vi in sel)
                {
                    if ((uint)vi >= (uint)doc.Vertices.Length) continue;
                    AppendCross(_xrayLineBatch3D, doc.Vertices[vi].Position, camScale * 0.85f, selCol);
                    if (++drawn >= maxDraw) break;
                }
            }

            if (Options.ShowNormals)
            {
                Vector4 nCol = new(0.2f, 0.95f, 0.55f, 0.85f);
                IEnumerable<int> targets = sel != null && sel.Count > 0
                    ? sel
                    : Enumerable.Range(0, Math.Min(doc.Vertices.Length, 25000));
                foreach (int vi in targets)
                {
                    if ((uint)vi >= (uint)doc.Vertices.Length) continue;
                    Vector3 p = doc.Vertices[vi].Position;
                    AddLine(_lineBatch3D, p, p + doc.Vertices[vi].Normal * 0.45f, nCol);
                }
            }
        }

        // Bones (X-Ray)
        if (Options.ShowBones && doc.Bones.Count > 0)
        {
            for (int i = 0; i < doc.Bones.Count; i++)
            {
                var b = doc.Bones[i];
                if ((b.Flags & PmxBoneFlags.Visible) == 0 && i != Options.SelectedBoneIndex)
                    continue;

                Vector3 head = useAnim && i < anim!.BoneWorldMatrices.Length
                    ? anim.BoneWorldMatrices[i].Translation
                    : b.Position;

                Vector3 tail = head;
                bool hasTail = false;
                if ((b.Flags & PmxBoneFlags.ConnectionByBone) != 0 && (uint)b.TailBoneIndex < (uint)doc.Bones.Count)
                {
                    tail = useAnim && b.TailBoneIndex < anim!.BoneWorldMatrices.Length
                        ? anim.BoneWorldMatrices[b.TailBoneIndex].Translation
                        : doc.Bones[b.TailBoneIndex].Position;
                    hasTail = Vector3.DistanceSquared(head, tail) > 1e-5f;
                }
                else if (b.TailPositionOffset.LengthSquared() > 1e-5f)
                {
                    tail = useAnim && i < anim!.BoneWorldMatrices.Length
                        ? Vector3.Transform(b.TailPositionOffset, anim.BoneWorldMatrices[i])
                        : head + b.TailPositionOffset;
                    hasTail = true;
                }

                bool isSelected = i == Options.SelectedBoneIndex;
                bool isIk = (b.Flags & PmxBoneFlags.Ik) != 0;
                Vector4 col = isSelected
                    ? new Vector4(1.0f, 0.35f, 0.2f, 1.0f)
                    : isIk
                        ? new Vector4(1.0f, 0.82f, 0.15f, 0.92f)
                        : new Vector4(0.25f, 0.78f, 1.0f, 0.82f);

                AppendOctahedron(_xrayLineBatch3D, head, isSelected ? camScale * 2.2f : camScale * 1.25f, col);
                if (hasTail)
                    AppendBonePrism(_xrayLineBatch3D, head, tail, col);
            }
        }

        // Rigid Bodies
        if (Options.ShowRigidBodies)
        {
            for (int i = 0; i < doc.RigidBodies.Count; i++)
            {
                var rb = doc.RigidBodies[i];
                Vector3 pos = rb.Position;
                Quaternion rot = MmdMath.CreateQuaternionFromEulerZxy(rb.Rotation);
                if (useAnim && anim!.Physics.TryGetBodyTransform(i, out Vector3 pPos, out Quaternion pRot))
                {
                    pos = pPos;
                    rot = pRot;
                }

                bool selRb = i == Options.SelectedRigidBodyIndex;
                Vector4 col = selRb
                    ? new Vector4(1f, 0.95f, 0.2f, 1f)
                    : rb.PhysicsMode switch
                    {
                        PmxRigidBodyPhysicsMode.FollowBone => new Vector4(0.25f, 0.92f, 0.45f, 0.72f),
                        PmxRigidBodyPhysicsMode.Dynamic => new Vector4(1.0f, 0.48f, 0.18f, 0.78f),
                        _ => new Vector4(0.95f, 0.80f, 0.22f, 0.78f)
                    };

                var targetBatch = selRb ? _xrayLineBatch3D : _lineBatch3D;
                switch (rb.Shape)
                {
                    case PmxRigidBodyShape.Sphere:
                        AppendWireSphere(targetBatch, pos, rot, rb.Size.X, col);
                        break;
                    case PmxRigidBodyShape.Box:
                        AppendWireBox(targetBatch, pos, rot, rb.Size, col);
                        break;
                    case PmxRigidBodyShape.Capsule:
                        AppendWireCapsule(targetBatch, pos, rot, rb.Size.X, rb.Size.Y, col);
                        break;
                }
            }
        }

        // Joints
        if (Options.ShowJoints)
        {
            for (int i = 0; i < doc.Joints.Count; i++)
            {
                var j = doc.Joints[i];
                bool selJ = i == Options.SelectedJointIndex;
                bool broken = j.RigidBodyA < 0 || j.RigidBodyA >= doc.RigidBodies.Count ||
                              j.RigidBodyB < 0 || j.RigidBodyB >= doc.RigidBodies.Count;
                Vector4 col = broken
                    ? new Vector4(1f, 0.15f, 0.25f, 1f)
                    : selJ
                        ? new Vector4(1f, 0.95f, 0.25f, 1f)
                        : new Vector4(0.85f, 0.35f, 1.0f, 0.85f);

                Quaternion rot = MmdMath.CreateQuaternionFromEulerZxy(j.Rotation);
                AppendWireBox(_xrayLineBatch3D, j.Position, rot, new Vector3(0.18f), col);
            }
        }

        // 3D Transform Gizmo (always X-Ray on top)
        if (Options.ShowGizmo && overlay?.Gizmo is { Visible: true } gizmo)
        {
            AppendGizmo(_xrayLineBatch3D, gizmo);
        }
    }

    private void BuildScreenOverlays(ViewportOverlayInput? overlay)
    {
        if (overlay == null) return;

        if (overlay.ShowBoxSelect)
        {
            Vector2 a = overlay.BoxStart;
            Vector2 b = overlay.BoxEnd;
            Vector4 c = new(0.30f, 0.76f, 1.0f, 0.95f);
            AddLine2D(_lineBatch2D, new Vector2(a.X, a.Y), new Vector2(b.X, a.Y), c);
            AddLine2D(_lineBatch2D, new Vector2(b.X, a.Y), new Vector2(b.X, b.Y), c);
            AddLine2D(_lineBatch2D, new Vector2(b.X, b.Y), new Vector2(a.X, b.Y), c);
            AddLine2D(_lineBatch2D, new Vector2(a.X, b.Y), new Vector2(a.X, a.Y), c);
        }

        if (overlay.LassoPoints is { Count: >= 2 } poly)
        {
            Vector4 c = new(1.0f, 0.72f, 0.20f, 0.95f);
            for (int i = 0; i < poly.Count - 1; i++)
                AddLine2D(_lineBatch2D, poly[i], poly[i + 1], c);
            AddLine2D(_lineBatch2D, poly[^1], poly[0], new Vector4(1.0f, 0.72f, 0.20f, 0.45f));
        }

        if (overlay.ShowBrushCursor)
        {
            Vector4 c = new(1.0f, 0.45f, 0.22f, 0.95f);
            const int segs = 40;
            for (int i = 0; i < segs; i++)
            {
                float a0 = i * (MathF.Tau / segs);
                float a1 = (i + 1) * (MathF.Tau / segs);
                Vector2 p0 = overlay.BrushCursorPos + new Vector2(MathF.Cos(a0), MathF.Sin(a0)) * overlay.BrushRadiusPx;
                Vector2 p1 = overlay.BrushCursorPos + new Vector2(MathF.Cos(a1), MathF.Sin(a1)) * overlay.BrushRadiusPx;
                AddLine2D(_lineBatch2D, p0, p1, c);
            }
        }
    }

    private void FlushOverlay3D(List<OverlayVertex> batch, Matrix4x4 viewProj, int vpW, int vpH, bool depthTest)
    {
        if (batch.Count == 0) return;
        EnsureOverlayBuffer(batch.Count);
        UploadOverlayVertices(batch);

        var cb = new OverlayCB { ViewProj = viewProj, ViewportSize = new Vector4(vpW, vpH, 0, 0) };
        UpdateConstantBuffer(_overlayCb, in cb);

        var ctx = _dm.Context;
        ctx.IASetInputLayout(_dm.OverlayInputLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.LineList);
        ctx.IASetVertexBuffer(0, _overlayVb!, (uint)Marshal.SizeOf<OverlayVertex>());
        ctx.VSSetShader(_dm.Overlay3DVs);
        ctx.PSSetShader(_dm.OverlayPs);
        ctx.VSSetConstantBuffer(0, _overlayCb);
        ctx.RSSetState(_dm.CullNoneState);
        ctx.OMSetBlendState(_dm.AlphaBlendState);
        ctx.OMSetDepthStencilState(depthTest ? _dm.DepthReadOnlyState : _dm.DepthNoneState);
        ctx.Draw((uint)batch.Count, 0);
    }

    private void FlushOverlay2D(List<OverlayVertex> batch, int vpW, int vpH)
    {
        if (batch.Count == 0) return;
        EnsureOverlayBuffer(batch.Count);
        UploadOverlayVertices(batch);

        var cb = new OverlayCB { ViewProj = Matrix4x4.Identity, ViewportSize = new Vector4(vpW, vpH, 0, 0) };
        UpdateConstantBuffer(_overlayCb, in cb);

        var ctx = _dm.Context;
        ctx.IASetInputLayout(_dm.OverlayInputLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.LineList);
        ctx.IASetVertexBuffer(0, _overlayVb!, (uint)Marshal.SizeOf<OverlayVertex>());
        ctx.VSSetShader(_dm.Overlay2DVs);
        ctx.PSSetShader(_dm.OverlayPs);
        ctx.VSSetConstantBuffer(0, _overlayCb);
        ctx.RSSetState(_dm.CullNoneState);
        ctx.OMSetBlendState(_dm.AlphaBlendState);
        ctx.OMSetDepthStencilState(_dm.DepthNoneState);
        ctx.Draw((uint)batch.Count, 0);
    }

    private void AppendGroundGrid(List<OverlayVertex> batch)
    {
        const int half = 20;
        const float step = 2f;
        Vector4 minor = new(0.24f, 0.27f, 0.33f, 0.42f);
        Vector4 major = new(0.34f, 0.38f, 0.46f, 0.65f);

        for (int i = -half; i <= half; i++)
        {
            if (i == 0) continue;
            float p = i * step;
            Vector4 c = (i % 5 == 0) ? major : minor;
            AddLine(batch, new Vector3(p, 0, -half * step), new Vector3(p, 0, half * step), c);
            AddLine(batch, new Vector3(-half * step, 0, p), new Vector3(half * step, 0, p), c);
        }

        // World XYZ Axes
        AddLine(batch, new Vector3(-half * step, 0, 0), new Vector3(half * step, 0, 0), new Vector4(0.92f, 0.28f, 0.30f, 0.85f));
        AddLine(batch, new Vector3(0, 0, -half * step), new Vector3(0, 0, half * step), new Vector4(0.26f, 0.56f, 0.98f, 0.85f));
        AddLine(batch, Vector3.Zero, new Vector3(0, 12f, 0), new Vector4(0.28f, 0.86f, 0.42f, 0.70f));
    }

    private void AppendGizmo(List<OverlayVertex> batch, TransformGizmo gizmo)
    {
        float scale = gizmo.ComputeWorldScale(Camera);
        foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
        {
            bool hi = gizmo.ActiveAxis == axis || gizmo.HoveredAxis == axis;
            Vector4 col = hi
                ? new Vector4(1f, 0.96f, 0.30f, 1f)
                : axis switch
                {
                    GizmoAxis.X => new Vector4(0.96f, 0.25f, 0.28f, 1f),
                    GizmoAxis.Y => new Vector4(0.25f, 0.92f, 0.38f, 1f),
                    _ => new Vector4(0.25f, 0.58f, 1.0f, 1f)
                };

            Vector3 dir = gizmo.GetAxisDirection(axis);
            if (gizmo.Mode == GizmoMode.Rotate)
            {
                Vector3 u = MmdMath.SafeNormalize(
                    MathF.Abs(dir.Y) < 0.9f ? Vector3.Cross(dir, Vector3.UnitY) : Vector3.Cross(dir, Vector3.UnitX),
                    Vector3.UnitX);
                Vector3 v = Vector3.Cross(dir, u);
                AppendCircle(batch, gizmo.Pivot, u, v, scale, col, 32);
            }
            else
            {
                Vector3 end = gizmo.Pivot + dir * scale;
                AddLine(batch, gizmo.Pivot, end, col);
                if (gizmo.Mode == GizmoMode.Scale)
                {
                    AppendWireBox(batch, end, Quaternion.Identity, new Vector3(scale * 0.08f), col);
                }
                else
                {
                    Vector3 u = MmdMath.SafeNormalize(
                        MathF.Abs(dir.Y) < 0.9f ? Vector3.Cross(dir, Vector3.UnitY) : Vector3.Cross(dir, Vector3.UnitX),
                        Vector3.UnitX);
                    Vector3 v = Vector3.Cross(dir, u);
                    Vector3 basePt = gizmo.Pivot + dir * (scale * 0.82f);
                    float r = scale * 0.08f;
                    AddLine(batch, end, basePt + u * r, col);
                    AddLine(batch, end, basePt - u * r, col);
                    AddLine(batch, end, basePt + v * r, col);
                    AddLine(batch, end, basePt - v * r, col);
                }
            }
        }
    }

    private static void AddLine(List<OverlayVertex> batch, Vector3 a, Vector3 b, Vector4 col)
    {
        batch.Add(new OverlayVertex(a, col));
        batch.Add(new OverlayVertex(b, col));
    }

    private static void AddLine2D(List<OverlayVertex> batch, Vector2 a, Vector2 b, Vector4 col)
    {
        batch.Add(new OverlayVertex(new Vector3(a.X, a.Y, 0f), col));
        batch.Add(new OverlayVertex(new Vector3(b.X, b.Y, 0f), col));
    }

    private static void AppendCross(List<OverlayVertex> batch, Vector3 p, float r, Vector4 col)
    {
        AddLine(batch, p - Vector3.UnitX * r, p + Vector3.UnitX * r, col);
        AddLine(batch, p - Vector3.UnitY * r, p + Vector3.UnitY * r, col);
        AddLine(batch, p - Vector3.UnitZ * r, p + Vector3.UnitZ * r, col);
    }

    private static void AppendOctahedron(List<OverlayVertex> batch, Vector3 c, float r, Vector4 col)
    {
        Vector3 px = c + Vector3.UnitX * r, nx = c - Vector3.UnitX * r;
        Vector3 py = c + Vector3.UnitY * r, ny = c - Vector3.UnitY * r;
        Vector3 pz = c + Vector3.UnitZ * r, nz = c - Vector3.UnitZ * r;
        AddLine(batch, py, px, col); AddLine(batch, py, nx, col); AddLine(batch, py, pz, col); AddLine(batch, py, nz, col);
        AddLine(batch, ny, px, col); AddLine(batch, ny, nx, col); AddLine(batch, ny, pz, col); AddLine(batch, ny, nz, col);
        AddLine(batch, px, pz, col); AddLine(batch, pz, nx, col); AddLine(batch, nx, nz, col); AddLine(batch, nz, px, col);
    }

    private static void AppendBonePrism(List<OverlayVertex> batch, Vector3 head, Vector3 tail, Vector4 col)
    {
        Vector3 d = tail - head;
        float len = d.Length();
        if (len < 1e-4f) return;
        Vector3 dir = d / len;
        Vector3 u = MmdMath.SafeNormalize(
            MathF.Abs(dir.Y) < 0.9f ? Vector3.Cross(dir, Vector3.UnitY) : Vector3.Cross(dir, Vector3.UnitX),
            Vector3.UnitX);
        Vector3 v = Vector3.Cross(dir, u);
        float w = MathF.Min(0.22f, len * 0.10f);
        Vector3 mid = head + dir * MathF.Min(len * 0.22f, 0.45f);
        Vector3 p0 = mid + u * w, p1 = mid + v * w, p2 = mid - u * w, p3 = mid - v * w;
        AddLine(batch, head, p0, col); AddLine(batch, head, p1, col); AddLine(batch, head, p2, col); AddLine(batch, head, p3, col);
        AddLine(batch, tail, p0, col); AddLine(batch, tail, p1, col); AddLine(batch, tail, p2, col); AddLine(batch, tail, p3, col);
    }

    private static void AppendCircle(List<OverlayVertex> batch, Vector3 c, Vector3 u, Vector3 v, float r, Vector4 col, int segs = 16)
    {
        for (int i = 0; i < segs; i++)
        {
            float a0 = i * (MathF.Tau / segs);
            float a1 = (i + 1) * (MathF.Tau / segs);
            AddLine(batch, c + (u * MathF.Cos(a0) + v * MathF.Sin(a0)) * r,
                           c + (u * MathF.Cos(a1) + v * MathF.Sin(a1)) * r, col);
        }
    }

    private static void AppendWireSphere(List<OverlayVertex> batch, Vector3 c, Quaternion rot, float r, Vector4 col)
    {
        Vector3 ux = Vector3.Transform(Vector3.UnitX, rot);
        Vector3 uy = Vector3.Transform(Vector3.UnitY, rot);
        Vector3 uz = Vector3.Transform(Vector3.UnitZ, rot);
        AppendCircle(batch, c, ux, uy, r, col, 16);
        AppendCircle(batch, c, uy, uz, r, col, 16);
        AppendCircle(batch, c, uz, ux, r, col, 16);
    }

    private static void AppendWireBox(List<OverlayVertex> batch, Vector3 c, Quaternion rot, Vector3 half, Vector4 col)
    {
        Span<Vector3> pts = stackalloc Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            Vector3 local = new(
                (i & 1) != 0 ? half.X : -half.X,
                (i & 2) != 0 ? half.Y : -half.Y,
                (i & 4) != 0 ? half.Z : -half.Z);
            pts[i] = c + Vector3.Transform(local, rot);
        }
        ReadOnlySpan<int> edges = [0,1, 2,3, 4,5, 6,7, 0,2, 1,3, 4,6, 5,7, 0,4, 1,5, 2,6, 3,7];
        for (int i = 0; i < edges.Length; i += 2)
            AddLine(batch, pts[edges[i]], pts[edges[i + 1]], col);
    }

    private static void AppendWireCapsule(List<OverlayVertex> batch, Vector3 c, Quaternion rot, float r, float h, Vector4 col)
    {
        Vector3 ux = Vector3.Transform(Vector3.UnitX, rot);
        Vector3 uy = Vector3.Transform(Vector3.UnitY, rot);
        Vector3 uz = Vector3.Transform(Vector3.UnitZ, rot);
        Vector3 top = c + uy * (h * 0.5f);
        Vector3 bot = c - uy * (h * 0.5f);
        AppendCircle(batch, top, ux, uz, r, col, 14);
        AppendCircle(batch, bot, ux, uz, r, col, 14);
        AddLine(batch, top + ux * r, bot + ux * r, col);
        AddLine(batch, top - ux * r, bot - ux * r, col);
        AddLine(batch, top + uz * r, bot + uz * r, col);
        AddLine(batch, top - uz * r, bot - uz * r, col);
    }

    private ID3D11Buffer CreateConstantBuffer<T>() where T : unmanaged
    {
        uint size = (uint)((Marshal.SizeOf<T>() + 15) & ~15);
        return _dm.Device.CreateBuffer(new BufferDescription
        {
            ByteWidth = size,
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ConstantBuffer,
            CPUAccessFlags = CpuAccessFlags.Write
        });
    }

    private void UpdateConstantBuffer<T>(ID3D11Buffer buf, in T data) where T : unmanaged
    {
        var mapped = _dm.Context.Map(buf, MapMode.WriteDiscard);
        try
        {
            unsafe { *(T*)mapped.DataPointer = data; }
        }
        finally
        {
            _dm.Context.Unmap(buf, 0);
        }
    }

    private void EnsureOverlayBuffer(int requiredVertices)
    {
        if (_overlayVb != null && _overlayVbCapacity >= requiredVertices) return;
        _overlayVb?.Dispose();
        _overlayVbCapacity = Math.Max(requiredVertices * 2, 16384);
        _overlayVb = _dm.Device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)(_overlayVbCapacity * Marshal.SizeOf<OverlayVertex>()),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.VertexBuffer,
            CPUAccessFlags = CpuAccessFlags.Write
        });
    }

    private void UploadOverlayVertices(List<OverlayVertex> batch)
    {
        var mapped = _dm.Context.Map(_overlayVb!, MapMode.WriteDiscard);
        try
        {
            unsafe
            {
                var dst = new Span<OverlayVertex>((void*)mapped.DataPointer, batch.Count);
                CollectionsMarshal.AsSpan(batch).CopyTo(dst);
            }
        }
        finally
        {
            _dm.Context.Unmap(_overlayVb!, 0);
        }
    }

    private void DisposeSizeDependentTargets()
    {
        _dsv?.Dispose(); _dsv = null;
        _depthTex?.Dispose(); _depthTex = null;
        _rtv?.Dispose(); _rtv = null;
        _msaaColor?.Dispose(); _msaaColor = null;
    }

    public void Dispose()
    {
        DisposeSizeDependentTargets();
        _overlayVb?.Dispose();
        _overlayCb.Dispose();
        _materialCb.Dispose();
        _frameCb.Dispose();
        _swapChain?.Dispose();
    }
}
