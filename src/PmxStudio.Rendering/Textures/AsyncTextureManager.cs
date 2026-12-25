using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Pfim;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace PmxStudio.Rendering.Textures;

public sealed class LoadedTextureEntry : IDisposable
{
    public string NormalizedPath { get; init; } = string.Empty;
    public ID3D11Texture2D? Texture { get; set; }
    public ID3D11ShaderResourceView? Srv { get; set; }
    public BitmapSource? Thumbnail { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsFailed { get; set; }

    public void Dispose()
    {
        Srv?.Dispose();
        Texture?.Dispose();
        Srv = null;
        Texture = null;
    }
}

public sealed class AsyncTextureManager : IDisposable
{
    private sealed record DecodedImage(string Key, byte[] RgbaPixels, int Width, int Height, BitmapSource? Thumbnail);

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly Dictionary<string, LoadedTextureEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<DecodedImage> _pendingUploads = new();
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public ID3D11ShaderResourceView WhiteSrv { get; }
    public ID3D11ShaderResourceView BlackSrv { get; }
    public ID3D11ShaderResourceView MissingTexSrv { get; }
    public ID3D11ShaderResourceView[] SharedToonSrvs { get; } = new ID3D11ShaderResourceView[10];

    private readonly List<ID3D11Texture2D> _builtinTextures = [];
    public event Action<string, BitmapSource>? ThumbnailReady;

    public AsyncTextureManager(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;

        WhiteSrv = CreateSolidTexture(255, 255, 255, 255);
        BlackSrv = CreateSolidTexture(0, 0, 0, 255);
        MissingTexSrv = CreateSoftMissingTexture();

        // Generate 10 standard MMD-compatible vertical toon ramp textures (embedded, zero file dependency)
        for (int i = 0; i < 10; i++)
            SharedToonSrvs[i] = CreateStandardToonTexture(i);
    }

    public void PreloadTextures(string baseDirectory, IReadOnlyList<string> relativePaths)
    {
        foreach (string rel in relativePaths)
        {
            if (string.IsNullOrWhiteSpace(rel)) continue;
            string full = ResolvePath(baseDirectory, rel);
            RequestTexture(full);
        }
    }

    public static string ResolvePath(string baseDirectory, string texturePath)
    {
        string normalized = texturePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized)) return Path.GetFullPath(normalized);
        if (string.IsNullOrEmpty(baseDirectory)) return normalized;
        return Path.GetFullPath(Path.Combine(baseDirectory, normalized));
    }

    public ID3D11ShaderResourceView GetTextureOrWhite(string fullPath) =>
        GetTextureOrFallback(fullPath, WhiteSrv);

    public ID3D11ShaderResourceView GetTextureOrFallback(string fullPath, ID3D11ShaderResourceView fallback)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return fallback;
        if (_cache.TryGetValue(fullPath, out var entry))
            return entry.Srv ?? fallback;

        RequestTexture(fullPath);
        return fallback;
    }

    public BitmapSource? TryGetThumbnail(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;
        return _cache.TryGetValue(fullPath, out var entry) ? entry.Thumbnail : null;
    }

    public void RequestTexture(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        if (_cache.ContainsKey(fullPath) || !_inFlight.TryAdd(fullPath, 1)) return;

        Task.Run(() =>
        {
            try
            {
                if (!File.Exists(fullPath))
                {
                    _pendingUploads.Enqueue(new DecodedImage(fullPath, [], 0, 0, null));
                    return;
                }

                byte[] fileBytes = File.ReadAllBytes(fullPath);
                if (DecodeImageByMagicBytes(fileBytes, fullPath, out byte[] rgba, out int w, out int h))
                {
                    var thumb = CreateFrozenThumbnail(rgba, w, h, 48);
                    _pendingUploads.Enqueue(new DecodedImage(fullPath, rgba, w, h, thumb));
                }
                else
                {
                    _pendingUploads.Enqueue(new DecodedImage(fullPath, [], 0, 0, null));
                }
            }
            catch
            {
                _pendingUploads.Enqueue(new DecodedImage(fullPath, [], 0, 0, null));
            }
            finally
            {
                _inFlight.TryRemove(fullPath, out _);
            }
        });
    }

    /// <summary>
    /// Uploads up to maxPerFrame decoded textures on the render thread to guarantee zero frame stutter.
    /// </summary>
    public bool ProcessPendingUploads(int maxPerFrame = 4)
    {
        bool anyUploaded = false;
        int count = 0;
        while (count < maxPerFrame && _pendingUploads.TryDequeue(out var img))
        {
            if (_cache.ContainsKey(img.Key)) continue;

            if (img.Width <= 0 || img.Height <= 0 || img.RgbaPixels.Length == 0)
            {
                _cache[img.Key] = new LoadedTextureEntry { NormalizedPath = img.Key, IsFailed = true };
                continue;
            }

            try
            {
                var (tex, srv) = UploadRgbaTexture(img.RgbaPixels, img.Width, img.Height);
                _cache[img.Key] = new LoadedTextureEntry
                {
                    NormalizedPath = img.Key,
                    Texture = tex,
                    Srv = srv,
                    Thumbnail = img.Thumbnail,
                    Width = img.Width,
                    Height = img.Height
                };
                if (img.Thumbnail != null)
                    ThumbnailReady?.Invoke(img.Key, img.Thumbnail);
                anyUploaded = true;
                count++;
            }
            catch
            {
                _cache[img.Key] = new LoadedTextureEntry { NormalizedPath = img.Key, IsFailed = true };
            }
        }
        return anyUploaded;
    }

    public void ClearExternalCache()
    {
        while (_pendingUploads.TryDequeue(out _)) { }
        foreach (var entry in _cache.Values)
            entry.Dispose();
        _cache.Clear();
    }

    private (ID3D11Texture2D, ID3D11ShaderResourceView) UploadRgbaTexture(byte[] rgba, int width, int height)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 0, // Auto generate mip chain!
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.GenerateMips
        };

        var tex = _device.CreateTexture2D(desc);
        uint rowPitch = (uint)(width * 4);
        unsafe
        {
            fixed (byte* ptr = rgba)
            {
                _context.UpdateSubresource(tex, 0, null, (IntPtr)ptr, rowPitch, 0);
            }
        }

        var srvDesc = new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = unchecked((uint)-1) }
        };
        var srv = _device.CreateShaderResourceView(tex, srvDesc);
        _context.GenerateMips(srv);
        return (tex, srv);
    }

    private ID3D11ShaderResourceView CreateSolidTexture(byte r, byte g, byte b, byte a)
    {
        byte[] px = [r, g, b, a];
        var (tex, srv) = CreateSimpleTexture(px, 1, 1);
        _builtinTextures.Add(tex);
        return srv;
    }

    private ID3D11ShaderResourceView CreateSoftMissingTexture()
    {
        // Subtle neutral light-gray checker so missing textures never blow out to harsh pure white
        const int sz = 16;
        byte[] rgba = new byte[sz * sz * 4];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                bool odd = ((x / 8) + (y / 8)) % 2 == 1;
                byte v = odd ? (byte)214 : (byte)228;
                int idx = (y * sz + x) * 4;
                rgba[idx + 0] = v;
                rgba[idx + 1] = v;
                rgba[idx + 2] = (byte)(v + 4);
                rgba[idx + 3] = 255;
            }
        }
        var (tex, srv) = CreateSimpleTexture(rgba, sz, sz);
        _builtinTextures.Add(tex);
        return srv;
    }

    private ID3D11ShaderResourceView CreateStandardToonTexture(int index)
    {
        // Classic MMD toon01..toon10 vertical shadow ramps (top = lit, bottom = shadow)
        const int h = 64;
        byte[] rgba = new byte[h * 4];
        (float r, float g, float b, float knee, float softness) = index switch
        {
            0 => (0.86f, 0.86f, 0.88f, 0.52f, 0.08f), // toon01 soft neutral
            1 => (0.76f, 0.72f, 0.78f, 0.50f, 0.06f), // toon02 cool soft shadow
            2 => (0.85f, 0.74f, 0.72f, 0.50f, 0.10f), // toon03 skin warm soft
            3 => (0.72f, 0.78f, 0.88f, 0.55f, 0.05f), // toon04 anime blue tint
            4 => (0.88f, 0.76f, 0.80f, 0.48f, 0.08f), // toon05 pinkish skin
            5 => (0.70f, 0.65f, 0.62f, 0.45f, 0.05f), // toon06 deeper warm
            6 => (0.64f, 0.64f, 0.70f, 0.48f, 0.04f), // toon07 crisp cel shadow
            7 => (0.82f, 0.78f, 0.72f, 0.55f, 0.14f), // toon08 smooth cream
            8 => (0.68f, 0.74f, 0.82f, 0.45f, 0.06f), // toon09 metallic cool
            _ => (0.60f, 0.58f, 0.62f, 0.42f, 0.04f), // toon10 high-contrast cel
        };

        for (int y = 0; y < h; y++)
        {
            float v = y / (float)(h - 1);
            float t = SmoothStep(knee - softness, knee + softness, v);
            float cr = 1f + (r - 1f) * t;
            float cg = 1f + (g - 1f) * t;
            float cb = 1f + (b - 1f) * t;
            int idx = y * 4;
            rgba[idx + 0] = (byte)Math.Clamp((int)(cr * 255f), 0, 255);
            rgba[idx + 1] = (byte)Math.Clamp((int)(cg * 255f), 0, 255);
            rgba[idx + 2] = (byte)Math.Clamp((int)(cb * 255f), 0, 255);
            rgba[idx + 3] = 255;
        }

        var (tex, srv) = CreateSimpleTexture(rgba, 1, h);
        _builtinTextures.Add(tex);
        return srv;
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(1e-4f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private (ID3D11Texture2D, ID3D11ShaderResourceView) CreateSimpleTexture(byte[] rgba, int width, int height)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Immutable,
            BindFlags = BindFlags.ShaderResource
        };

        unsafe
        {
            fixed (byte* ptr = rgba)
            {
                var init = new SubresourceData((IntPtr)ptr, (uint)(width * 4));
                var tex = _device.CreateTexture2D(desc, [init]);
                var srv = _device.CreateShaderResourceView(tex);
                return (tex, srv);
            }
        }
    }

    public static bool DecodeImageByMagicBytes(byte[] bytes, string filePath, out byte[] rgba, out int width, out int height)
    {
        rgba = [];
        width = 0;
        height = 0;
        if (bytes.Length < 4) return false;

        // 1. Magic-byte DDS detection ("DDS ")
        bool isDds = bytes[0] == (byte)'D' && bytes[1] == (byte)'D' && bytes[2] == (byte)'S' && bytes[3] == (byte)' ';
        // 2. Standard WIC magic bytes: PNG, JPEG, BMP, GIF, TIFF
        bool isWic =
            (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) || // PNG
            (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) ||                     // JPEG
            (bytes[0] == 0x42 && bytes[1] == 0x4D) ||                                         // BMP
            (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) ||                     // GIF
            (bytes[0] == 0x49 && bytes[1] == 0x49 && bytes[2] == 0x2A) ||                     // TIFF LE
            (bytes[0] == 0x4D && bytes[1] == 0x4D && bytes[2] == 0x00);                       // TIFF BE

        if (isDds || filePath.EndsWith(".tga", StringComparison.OrdinalIgnoreCase))
        {
            if (TryDecodeWithPfim(bytes, out rgba, out width, out height))
                return true;
        }

        if (isWic && TryDecodeWithWic(bytes, out rgba, out width, out height))
            return true;

        // Fallback: try Pfim (handles .spa/.sph secretly being TGA or DDS), then WIC
        if (TryDecodeWithPfim(bytes, out rgba, out width, out height))
            return true;
        return TryDecodeWithWic(bytes, out rgba, out width, out height);
    }

    private static bool TryDecodeWithWic(byte[] bytes, out byte[] rgba, out int width, out int height)
    {
        rgba = [];
        width = 0;
        height = 0;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return false;
            BitmapSource frame = decoder.Frames[0];
            if (frame.Format != PixelFormats.Bgra32)
                frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

            width = frame.PixelWidth;
            height = frame.PixelHeight;
            int stride = width * 4;
            byte[] bgra = new byte[stride * height];
            frame.CopyPixels(bgra, stride, 0);

            // Convert BGRA -> RGBA for D3D11 R8G8B8A8_UNorm
            for (int i = 0; i < bgra.Length; i += 4)
            {
                (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
            }
            rgba = bgra;
            return width > 0 && height > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDecodeWithPfim(byte[] bytes, out byte[] rgba, out int width, out int height)
    {
        rgba = [];
        width = 0;
        height = 0;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using IImage img = Pfimage.FromStream(ms);
            width = img.Width;
            height = img.Height;
            if (width <= 0 || height <= 0) return false;

            rgba = new byte[width * height * 4];
            byte[] src = img.Data;
            int stride = img.Stride;

            switch (img.Format)
            {
                case Pfim.ImageFormat.Rgba32:
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = y * stride;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int s = srcRow + x * 4;
                            int d = dstRow + x * 4;
                            rgba[d + 0] = src[s + 2]; // B->R
                            rgba[d + 1] = src[s + 1];
                            rgba[d + 2] = src[s + 0]; // R->B
                            rgba[d + 3] = src[s + 3];
                        }
                    }
                    return true;

                case Pfim.ImageFormat.Rgb24:
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = y * stride;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int s = srcRow + x * 3;
                            int d = dstRow + x * 4;
                            rgba[d + 0] = src[s + 2];
                            rgba[d + 1] = src[s + 1];
                            rgba[d + 2] = src[s + 0];
                            rgba[d + 3] = 255;
                        }
                    }
                    return true;

                case Pfim.ImageFormat.Rgb8:
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = y * stride;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            byte v = src[srcRow + x];
                            int d = dstRow + x * 4;
                            rgba[d + 0] = v;
                            rgba[d + 1] = v;
                            rgba[d + 2] = v;
                            rgba[d + 3] = 255;
                        }
                    }
                    return true;

                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static BitmapSource? CreateFrozenThumbnail(byte[] rgba, int width, int height, int maxEdge)
    {
        try
        {
            int tw = width >= height ? maxEdge : Math.Max(1, (int)(maxEdge * (width / (float)height)));
            int th = height > width ? maxEdge : Math.Max(1, (int)(maxEdge * (height / (float)width)));
            byte[] bgra = new byte[tw * th * 4];

            for (int y = 0; y < th; y++)
            {
                int sy = Math.Min(height - 1, (int)(y * (height / (float)th)));
                for (int x = 0; x < tw; x++)
                {
                    int sx = Math.Min(width - 1, (int)(x * (width / (float)tw)));
                    int s = (sy * width + sx) * 4;
                    int d = (y * tw + x) * 4;
                    bgra[d + 0] = rgba[s + 2];
                    bgra[d + 1] = rgba[s + 1];
                    bgra[d + 2] = rgba[s + 0];
                    bgra[d + 3] = rgba[s + 3];
                }
            }

            var bmp = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgra32, null, bgra, tw * 4);
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        ClearExternalCache();
        WhiteSrv.Dispose();
        BlackSrv.Dispose();
        MissingTexSrv.Dispose();
        foreach (var s in SharedToonSrvs) s.Dispose();
        foreach (var t in _builtinTextures) t.Dispose();
    }
}
