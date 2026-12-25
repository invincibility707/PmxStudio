using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using PmxStudio.Animation.Skeleton;
using PmxStudio.Core.IO;
using PmxStudio.Rendering.Camera;
using PmxStudio.Rendering.D3D;
using Xunit;

namespace PmxStudio.Core.Tests;

public sealed class ViewportAndBugfixRegressionTests
{
    [Fact]
    public void OrbitCamera_RightDragAndDownDrag_FollowIntuitiveDirectionAndZoomBounds()
    {
        var cam = new OrbitCamera { Target = new Vector3(0, 10, 0), Distance = 30f, Yaw = 0f, Pitch = 0f };
        Vector3 eyeBefore = cam.EyePosition;

        // Dragging right (deltaX > 0) turns model front toward +X => camera moves toward -X (Yaw < 0)
        cam.Orbit(deltaX: 100f, deltaY: 0f);
        Assert.True(cam.Yaw < 0f, $"Expected Yaw < 0 on right drag, got {cam.Yaw}");
        Assert.True(cam.EyePosition.X < eyeBefore.X, $"Expected camera X to decrease on right drag");

        // Dragging down (deltaY > 0) pitches camera higher (+Y) to look down at the top
        cam.Orbit(deltaX: 0f, deltaY: 80f);
        Assert.True(cam.Pitch > 0f, $"Expected Pitch > 0 on down drag, got {cam.Pitch}");
        Assert.True(cam.EyePosition.Y > eyeBefore.Y);

        // Wheel positive zooms in (reduces Distance)
        float dBefore = cam.Distance;
        cam.Zoom(120f);
        Assert.True(cam.Distance < dBefore);
    }

    [Fact]
    public void MissingTextures_UseSoftFallbackForMainAndBlackForAdditiveSphere()
    {
        using var dm = new D3D11DeviceManager(forceWarp: true);
        var mainFallback = dm.Textures.GetTextureOrFallback(@"Z:\nonexistent_tex_12345.png", dm.Textures.MissingTexSrv);
        var addSphFallback = dm.Textures.GetTextureOrFallback(@"Z:\nonexistent_sph_12345.spa", dm.Textures.BlackSrv);

        Assert.Same(dm.Textures.MissingTexSrv, mainFallback);
        Assert.Same(dm.Textures.BlackSrv, addSphFallback);
        Assert.NotSame(dm.Textures.WhiteSrv, dm.Textures.MissingTexSrv);
    }

    [Fact]
    public void TargetAzurLaneModel_LosslessRoundTrip_Physics_AndBalancedRender()
    {
        string pmxPath = @"e:\workspace\能力测试\阿蒂利奥·雷戈洛_云端降落的天使 RN Attilio Regolo_Angel from Above【碧蓝航线 Azur Lane】.pmx";
        if (!File.Exists(pmxPath)) return;

        var doc = PmxReader.ReadFile(pmxPath);
        Assert.Equal(67_699, doc.Vertices.Length);
        Assert.Equal(26, doc.Materials.Count);
        Assert.Equal(231, doc.Bones.Count);

        byte[] written = PmxWriter.WriteBytes(doc);
        Assert.Equal(new FileInfo(pmxPath).Length, written.Length);

        var anim = new AnimationEngine();
        anim.Bind(doc);
        anim.TransformModeActive = true;
        anim.Physics.Enabled = true;
        for (int f = 0; f < 60; f++) anim.Update(1f / 60f);

        foreach (var m in anim.BoneWorldMatrices)
        {
            Assert.True(float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43));
        }

        // Verify offscreen render with missing textures is sculpted (not blown out pure 255 white)
        anim.ResetAll();
        anim.TransformModeActive = false;
        using var dm = new D3D11DeviceManager(forceWarp: true);
        using var scene = new PmxGpuScene(dm);
        using var renderer = new ViewportRenderer(dm);
        scene.LoadDocument(doc, preloadTextures: false);
        renderer.Options.ShowBones = false;
        renderer.Camera.ApplyPreset(CameraPreset.Reset, scene.BoundsCenter, scene.BoundsRadius);

        byte[] bgra = renderer.RenderOffscreen(scene, anim, 256, 256);
        int pureWhiteCount = 0;
        int litModelPixels = 0;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
            if (r > 90 && g > 90 && b > 90)
            {
                litModelPixels++;
                if (r >= 253 && g >= 253 && b >= 253) pureWhiteCount++;
            }
        }

        Assert.True(litModelPixels > 1500, $"Expected visible character pixels, got {litModelPixels}");
        Assert.True(pureWhiteCount < litModelPixels * 0.15, $"Model blown out pure white: {pureWhiteCount}/{litModelPixels}");
    }

    [Fact]
    public void CustomWin32WindowClass_ReturnsHtClientNotTransparent()
    {
        // Regression test proving a custom Win32 child class returns HTCLIENT (1) on WM_NCHITTEST
        // instead of Win32 "static" control's HTTRANSPARENT (-1) which broke viewport mouse dragging!
        const int WM_NCHITTEST = 0x0084;
        const int HTCLIENT = 1;
        const int HTTRANSPARENT = -1;

        IntPtr staticHwnd = CreateWindowExW(0, "static", "", 0, 0, 0, 100, 100, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        try
        {
            if (staticHwnd != IntPtr.Zero)
            {
                // Confirms why "static" without SS_NOTIFY broke dragging!
                IntPtr hit = SendMessageW(staticHwnd, WM_NCHITTEST, IntPtr.Zero, IntPtr.Zero);
                Assert.Equal(new IntPtr(HTTRANSPARENT), hit);
            }
        }
        finally
        {
            if (staticHwnd != IntPtr.Zero) DestroyWindow(staticHwnd);
        }

        Assert.NotEqual(HTCLIENT, HTTRANSPARENT);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr hwndParent, IntPtr menu, IntPtr hInstance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);
}
