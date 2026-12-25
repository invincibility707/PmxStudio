using System.Runtime.InteropServices;
using System.Text;
using PmxStudio.Rendering.Shaders;
using PmxStudio.Rendering.Textures;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace PmxStudio.Rendering.D3D;

public sealed class D3D11DeviceManager : IDisposable
{
    public const int ShadowMapSize = 2048;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IDXGIFactory2 DxgiFactory { get; }
    public bool IsWarpFallback { get; }
    public uint MsaaSampleCount { get; }
    public uint MsaaQuality { get; }

    public ID3D11VertexShader MmdVs { get; }
    public ID3D11VertexShader ShadowVs { get; }
    public ID3D11VertexShader EdgeVs { get; }
    public ID3D11PixelShader MmdPs { get; }
    public ID3D11PixelShader EdgePs { get; }
    public ID3D11PixelShader WirePs { get; }
    public ID3D11InputLayout MmdInputLayout { get; }

    public ID3D11VertexShader Overlay3DVs { get; }
    public ID3D11VertexShader Overlay2DVs { get; }
    public ID3D11PixelShader OverlayPs { get; }
    public ID3D11InputLayout OverlayInputLayout { get; }

    public ID3D11RasterizerState CullBackState { get; }
    public ID3D11RasterizerState CullNoneState { get; }
    public ID3D11RasterizerState CullFrontState { get; }
    public ID3D11RasterizerState WireframeState { get; }
    public ID3D11RasterizerState ShadowRasterState { get; }

    public ID3D11DepthStencilState DepthDefaultState { get; }
    public ID3D11DepthStencilState DepthReadOnlyState { get; }
    public ID3D11DepthStencilState DepthNoneState { get; }

    public ID3D11BlendState AlphaBlendState { get; }
    public ID3D11BlendState OpaqueBlendState { get; }

    public ID3D11SamplerState LinearWrapSampler { get; }
    public ID3D11SamplerState ToonClampSampler { get; }
    public ID3D11SamplerState ShadowCmpSampler { get; }

    public ID3D11Texture2D ShadowMapTexture { get; }
    public ID3D11DepthStencilView ShadowMapDsv { get; }
    public ID3D11ShaderResourceView ShadowMapSrv { get; }

    public AsyncTextureManager Textures { get; }

    public D3D11DeviceManager(bool forceWarp = false)
    {
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1];
        ID3D11Device? dev = null;
        ID3D11DeviceContext? ctx = null;

        if (!forceWarp)
        {
            var res = D3D11.D3D11CreateDevice(
                null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels,
                out dev, out ctx);
            if (res.Failure || dev == null || ctx == null)
            {
                dev?.Dispose();
                ctx?.Dispose();
                dev = null;
                ctx = null;
            }
        }

        if (dev == null || ctx == null)
        {
            IsWarpFallback = true;
            var res = D3D11.D3D11CreateDevice(
                null, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels,
                out dev, out ctx);
            res.CheckError();
        }

        Device = dev!;
        Context = ctx!;

        using var dxgiDev = Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDev.GetAdapter();
        DxgiFactory = adapter.GetParent<IDXGIFactory2>();

        // Determine supported MSAA sample count (prefer 4x MSAA)
        uint quality = Device.CheckMultisampleQualityLevels(Format.B8G8R8A8_UNorm, 4);
        if (quality > 0 && !IsWarpFallback)
        {
            MsaaSampleCount = 4;
            MsaaQuality = quality - 1;
        }
        else
        {
            MsaaSampleCount = 1;
            MsaaQuality = 0;
        }

        // Compile all HLSL shaders
        byte[] mmdVsBc = CompileShader(ShaderSources.MmdMeshHlsl, "VS_Main", "vs_5_0");
        byte[] shadowVsBc = CompileShader(ShaderSources.MmdMeshHlsl, "VS_Shadow", "vs_5_0");
        byte[] edgeVsBc = CompileShader(ShaderSources.MmdMeshHlsl, "VS_Edge", "vs_5_0");
        byte[] mmdPsBc = CompileShader(ShaderSources.MmdMeshHlsl, "PS_Main", "ps_5_0");
        byte[] edgePsBc = CompileShader(ShaderSources.MmdMeshHlsl, "PS_Edge", "ps_5_0");
        byte[] wirePsBc = CompileShader(ShaderSources.MmdMeshHlsl, "PS_Wireframe", "ps_5_0");

        MmdVs = Device.CreateVertexShader(mmdVsBc);
        ShadowVs = Device.CreateVertexShader(shadowVsBc);
        EdgeVs = Device.CreateVertexShader(edgeVsBc);
        MmdPs = Device.CreatePixelShader(mmdPsBc);
        EdgePs = Device.CreatePixelShader(edgePsBc);
        WirePs = Device.CreatePixelShader(wirePsBc);

        MmdInputLayout = Device.CreateInputLayout(
        [
            new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
            new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
            new InputElementDescription("TEXCOORD", 1, Format.R32G32B32A32_Float, 32, 0),
            new InputElementDescription("BLENDINDICES", 0, Format.R32G32B32A32_SInt, 48, 0),
            new InputElementDescription("BLENDWEIGHT", 0, Format.R32G32B32A32_Float, 64, 0),
            new InputElementDescription("TEXCOORD", 2, Format.R32G32B32_Float, 80, 0),
            new InputElementDescription("TEXCOORD", 3, Format.R32G32B32_Float, 92, 0),
            new InputElementDescription("TEXCOORD", 4, Format.R32G32B32_Float, 104, 0),
            new InputElementDescription("TEXCOORD", 5, Format.R32_Float, 116, 0),
            new InputElementDescription("TEXCOORD", 6, Format.R32_UInt, 120, 0)
        ], mmdVsBc);

        byte[] ov3dVsBc = CompileShader(ShaderSources.OverlayHlsl, "VS_Overlay3D", "vs_5_0");
        byte[] ov2dVsBc = CompileShader(ShaderSources.OverlayHlsl, "VS_Overlay2D", "vs_5_0");
        byte[] ovPsBc = CompileShader(ShaderSources.OverlayHlsl, "PS_Overlay", "ps_5_0");

        Overlay3DVs = Device.CreateVertexShader(ov3dVsBc);
        Overlay2DVs = Device.CreateVertexShader(ov2dVsBc);
        OverlayPs = Device.CreatePixelShader(ovPsBc);
        OverlayInputLayout = Device.CreateInputLayout(
        [
            new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
            new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 12, 0)
        ], ov3dVsBc);

        // Rasterizer states (PMX triangles are CW front-facing in LH coordinates!)
        CullBackState = Device.CreateRasterizerState(new RasterizerDescription(CullMode.Back, FillMode.Solid)
        {
            FrontCounterClockwise = false,
            MultisampleEnable = true,
            AntialiasedLineEnable = true
        });
        CullNoneState = Device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
        {
            FrontCounterClockwise = false,
            MultisampleEnable = true,
            AntialiasedLineEnable = true
        });
        CullFrontState = Device.CreateRasterizerState(new RasterizerDescription(CullMode.Front, FillMode.Solid)
        {
            FrontCounterClockwise = false,
            MultisampleEnable = true
        });
        WireframeState = Device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Wireframe)
        {
            DepthBias = -50,
            SlopeScaledDepthBias = -1.0f,
            AntialiasedLineEnable = true
        });
        ShadowRasterState = Device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
        {
            DepthBias = 2500,
            SlopeScaledDepthBias = 1.5f
        });

        DepthDefaultState = Device.CreateDepthStencilState(DepthStencilDescription.Default);
        DepthReadOnlyState = Device.CreateDepthStencilState(DepthStencilDescription.DepthRead);
        DepthNoneState = Device.CreateDepthStencilState(DepthStencilDescription.None);

        AlphaBlendState = Device.CreateBlendState(BlendDescription.NonPremultiplied);
        OpaqueBlendState = Device.CreateBlendState(BlendDescription.Opaque);

        LinearWrapSampler = Device.CreateSamplerState(new SamplerDescription(
            Filter.Anisotropic, TextureAddressMode.Wrap, TextureAddressMode.Wrap, TextureAddressMode.Wrap,
            0f, 8, ComparisonFunction.Never, 0f, float.MaxValue));
        ToonClampSampler = Device.CreateSamplerState(new SamplerDescription(
            Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
        ShadowCmpSampler = Device.CreateSamplerState(new SamplerDescription(
            Filter.ComparisonMinMagLinearMipPoint, TextureAddressMode.Border, TextureAddressMode.Border, TextureAddressMode.Border,
            0f, 1, ComparisonFunction.LessEqual, 0f, float.MaxValue)
        {
            BorderColor = new Vortice.Mathematics.Color4(1f, 1f, 1f, 1f)
        });

        // Directional Shadow Map (2048x2048)
        ShadowMapTexture = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = ShadowMapSize,
            Height = ShadowMapSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R24G8_Typeless,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.DepthStencil | BindFlags.ShaderResource
        });
        ShadowMapDsv = Device.CreateDepthStencilView(ShadowMapTexture, new DepthStencilViewDescription
        {
            Format = Format.D24_UNorm_S8_UInt,
            ViewDimension = DepthStencilViewDimension.Texture2D
        });
        ShadowMapSrv = Device.CreateShaderResourceView(ShadowMapTexture, new ShaderResourceViewDescription
        {
            Format = Format.R24_UNorm_X8_Typeless,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
        });

        Textures = new AsyncTextureManager(Device, Context);
    }

    public static byte[] CompileShader(string hlsl, string entryPoint, string profile)
    {
        var hr = Compiler.Compile(
            hlsl,
            entryPoint,
            $"{entryPoint}.hlsl",
            profile,
            out Blob? code,
            out Blob? errors);

        using (errors)
        using (code)
        {
            if (hr.Failure || code == null)
            {
                string msg = errors != null
                    ? errors.AsString()
                    : hr.ToString();
                throw new InvalidOperationException($"HLSL 着色器编译失败 ({entryPoint}/{profile}): {msg}");
            }

            return code.AsSpan().ToArray();
        }
    }

    public void Dispose()
    {
        Textures.Dispose();
        ShadowMapSrv.Dispose();
        ShadowMapDsv.Dispose();
        ShadowMapTexture.Dispose();
        ShadowCmpSampler.Dispose();
        ToonClampSampler.Dispose();
        LinearWrapSampler.Dispose();
        OpaqueBlendState.Dispose();
        AlphaBlendState.Dispose();
        DepthNoneState.Dispose();
        DepthReadOnlyState.Dispose();
        DepthDefaultState.Dispose();
        ShadowRasterState.Dispose();
        WireframeState.Dispose();
        CullFrontState.Dispose();
        CullNoneState.Dispose();
        CullBackState.Dispose();
        OverlayInputLayout.Dispose();
        OverlayPs.Dispose();
        Overlay2DVs.Dispose();
        Overlay3DVs.Dispose();
        MmdInputLayout.Dispose();
        WirePs.Dispose();
        EdgePs.Dispose();
        MmdPs.Dispose();
        EdgeVs.Dispose();
        ShadowVs.Dispose();
        MmdVs.Dispose();
        DxgiFactory.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}
