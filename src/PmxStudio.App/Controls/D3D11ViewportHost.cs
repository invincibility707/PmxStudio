using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PmxStudio.Animation.Skeleton;
using PmxStudio.Rendering.D3D;

namespace PmxStudio.App.Controls;

public readonly record struct ViewportPointerEvent(
    Vector2 PixelPos,
    int ViewportWidth,
    int ViewportHeight,
    MouseButton? Button,
    bool LeftDown,
    bool RightDown,
    bool MiddleDown,
    bool Shift,
    bool Ctrl,
    bool Alt,
    int WheelDelta);

public sealed class D3D11ViewportHost : HwndHost
{
    public const string ViewportWindowClassName = "PmxStudioD3D11ViewportClass";

    private const uint CS_VREDRAW = 0x0001;
    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_DBLCLKS = 0x0008;
    private const uint CS_OWNDC = 0x0020;

    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;

    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_CAPTURECHANGED = 0x0215;
    private const int WM_DROPFILES = 0x0233;

    private const int HTCLIENT = 1;
    private const int MA_ACTIVATE = 1;
    private const int IDC_ARROW = 32512;

    private delegate IntPtr Win32WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly object s_classLock = new();
    private static bool s_classRegistered;
    // Keep delegate alive for the lifetime of the process so Win32 never calls a collected thunk.
    private static readonly Win32WndProc s_defaultWndProc = StaticClassWndProc;
    private static IntPtr s_arrowCursor;

    private IntPtr _hwnd;
    private int _pixelWidth = 640;
    private int _pixelHeight = 480;
    private bool _leftDown, _rightDown, _middleDown;
    private bool _renderingHooked;

    private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();
    private int _fpsFrames;
    private long _lastFrameTicks;

    public IntPtr ViewportHandle => _hwnd;
    public ViewportRenderer? Renderer { get; private set; }
    public Func<PmxGpuScene?>? SceneProvider { get; set; }
    public Func<AnimationEngine?>? AnimationProvider { get; set; }
    public Func<ViewportOverlayInput?>? OverlayProvider { get; set; }
    public Action<float>? BeforeRenderTick { get; set; }
    public double CurrentFps { get; private set; }

    public event Action<ViewportPointerEvent>? PointerDown;
    public event Action<ViewportPointerEvent>? PointerMove;
    public event Action<ViewportPointerEvent>? PointerUp;
    public event Action<ViewportPointerEvent>? PointerWheel;
    public event Action? PointerCaptureLost;
    public event Action<string[]>? FilesDropped;
    public event Action<Key, ModifierKeys>? ViewportKeyDown;
    public event Action<double>? FpsUpdated;

    public static bool EnsureWindowClassRegistered()
    {
        lock (s_classLock)
        {
            if (s_classRegistered) return true;

            s_arrowCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_ARROW));
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_OWNDC | CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_defaultWndProc),
                cbClsExtra = 0,
                cbWndExtra = 0,
                hInstance = GetModuleHandle(null),
                hIcon = IntPtr.Zero,
                hCursor = s_arrowCursor,
                hbrBackground = IntPtr.Zero,
                lpszMenuName = null,
                lpszClassName = ViewportWindowClassName,
                hIconSm = IntPtr.Zero
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                const int ERROR_CLASS_ALREADY_EXISTS = 1410;
                if (err != ERROR_CLASS_ALREADY_EXISTS)
                    return false;
            }

            s_classRegistered = true;
            return true;
        }
    }

    private static IntPtr StaticClassWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_NCHITTEST)
            return new IntPtr(HTCLIENT);
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void AttachRenderer(ViewportRenderer renderer)
    {
        Renderer = renderer;
        if (_hwnd != IntPtr.Zero)
        {
            renderer.InitializeForHwnd(_hwnd, _pixelWidth, _pixelHeight);
        }
    }

    public bool IsCursorOverViewport()
    {
        if (_hwnd == IntPtr.Zero || !IsVisible) return false;
        if (!GetCursorPos(out POINT pt) || !GetWindowRect(_hwnd, out RECT rc)) return false;
        return pt.X >= rc.Left && pt.X <= rc.Right && pt.Y >= rc.Top && pt.Y <= rc.Bottom;
    }

    public void DispatchExternalWheel(int wheelDelta)
    {
        if (_hwnd == IntPtr.Zero) return;
        GetCursorPos(out POINT pt);
        ScreenToClient(_hwnd, ref pt);
        PointerWheel?.Invoke(MakePointerEventFromPoint(pt.X, pt.Y, null, wheelDelta));
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureWindowClassRegistered();
        UpdatePixelDimensions(ActualWidth, ActualHeight);

        _hwnd = CreateWindowExW(
            0,
            ViewportWindowClassName,
            string.Empty,
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0, _pixelWidth, _pixelHeight,
            hwndParent.Handle,
            IntPtr.Zero,
            GetModuleHandle(null),
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"创建 D3D11 视口子窗口失败 (Win32Error={Marshal.GetLastWin32Error()})");

        DragAcceptFiles(_hwnd, true);
        Renderer?.InitializeForHwnd(_hwnd, _pixelWidth, _pixelHeight);

        _lastFrameTicks = Stopwatch.GetTimestamp();
        if (!_renderingHooked)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
            _renderingHooked = true;
        }

        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _renderingHooked = false;
        }
        if (hwnd.Handle != IntPtr.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }
        _hwnd = IntPtr.Zero;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdatePixelDimensions(sizeInfo.NewSize.Width, sizeInfo.NewSize.Height);
        Renderer?.Resize(_pixelWidth, _pixelHeight);
    }

    private void UpdatePixelDimensions(double dipW, double dipH)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        _pixelWidth = Math.Max(1, (int)Math.Round(Math.Max(1, dipW) * dpi.DpiScaleX));
        _pixelHeight = Math.Max(1, (int)Math.Round(Math.Max(1, dipH) * dpi.DpiScaleY));
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (Renderer == null || _hwnd == IntPtr.Zero || !IsVisible) return;

        long now = Stopwatch.GetTimestamp();
        float dt = (float)(now - _lastFrameTicks) / Stopwatch.Frequency;
        _lastFrameTicks = now;
        dt = Math.Clamp(dt, 0f, 0.05f);

        BeforeRenderTick?.Invoke(dt);

        var scene = SceneProvider?.Invoke();
        if (scene != null)
        {
            Renderer.RenderFrame(scene, AnimationProvider?.Invoke(), OverlayProvider?.Invoke());
        }

        _fpsFrames++;
        if (_fpsWatch.ElapsedMilliseconds >= 400)
        {
            CurrentFps = _fpsFrames / (_fpsWatch.ElapsedMilliseconds / 1000.0);
            _fpsFrames = 0;
            _fpsWatch.Restart();
            FpsUpdated?.Invoke(CurrentFps);
        }
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                handled = true;
                return new IntPtr(HTCLIENT);

            case WM_MOUSEACTIVATE:
                SetFocus(hwnd);
                handled = true;
                return new IntPtr(MA_ACTIVATE);

            case WM_SETCURSOR:
                if ((lParam.ToInt64() & 0xFFFF) == HTCLIENT)
                {
                    SetCursor(s_arrowCursor != IntPtr.Zero ? s_arrowCursor : LoadCursor(IntPtr.Zero, new IntPtr(IDC_ARROW)));
                    handled = true;
                    return new IntPtr(1);
                }
                break;

            case WM_ERASEBKGND:
                handled = true;
                return new IntPtr(1);

            case WM_PAINT:
                ValidateRect(hwnd, IntPtr.Zero);
                handled = true;
                return IntPtr.Zero;

            case WM_CAPTURECHANGED:
                _leftDown = _rightDown = _middleDown = false;
                PointerCaptureLost?.Invoke();
                handled = true;
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                SetFocus(hwnd);
                SetCapture(hwnd);
                _leftDown = true;
                PointerDown?.Invoke(MakePointerEvent(lParam, MouseButton.Left, 0));
                handled = true;
                return IntPtr.Zero;

            case WM_LBUTTONUP:
                _leftDown = false;
                if (!_leftDown && !_rightDown && !_middleDown) ReleaseCapture();
                PointerUp?.Invoke(MakePointerEvent(lParam, MouseButton.Left, 0));
                handled = true;
                return IntPtr.Zero;

            case WM_RBUTTONDOWN:
                SetFocus(hwnd);
                SetCapture(hwnd);
                _rightDown = true;
                PointerDown?.Invoke(MakePointerEvent(lParam, MouseButton.Right, 0));
                handled = true;
                return IntPtr.Zero;

            case WM_RBUTTONUP:
                _rightDown = false;
                if (!_leftDown && !_rightDown && !_middleDown) ReleaseCapture();
                PointerUp?.Invoke(MakePointerEvent(lParam, MouseButton.Right, 0));
                handled = true;
                return IntPtr.Zero;

            case WM_MBUTTONDOWN:
                SetFocus(hwnd);
                SetCapture(hwnd);
                _middleDown = true;
                PointerDown?.Invoke(MakePointerEvent(lParam, MouseButton.Middle, 0));
                handled = true;
                return IntPtr.Zero;

            case WM_MBUTTONUP:
                _middleDown = false;
                if (!_leftDown && !_rightDown && !_middleDown) ReleaseCapture();
                PointerUp?.Invoke(MakePointerEvent(lParam, MouseButton.Middle, 0));
                handled = true;
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                PointerMove?.Invoke(MakePointerEvent(lParam, null, 0));
                handled = true;
                return IntPtr.Zero;

            case WM_MOUSEWHEEL:
                int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                GetCursorPos(out POINT pt);
                ScreenToClient(hwnd, ref pt);
                PointerWheel?.Invoke(MakePointerEventFromPoint(pt.X, pt.Y, null, delta));
                handled = true;
                return IntPtr.Zero;

            case WM_DROPFILES:
                HandleDropFiles(wParam);
                handled = true;
                return IntPtr.Zero;

            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                int vk = wParam.ToInt32();
                Key key = KeyInterop.KeyFromVirtualKey(vk);
                ModifierKeys mods = ModifierKeys.None;
                if ((GetKeyState(0x11) & 0x8000) != 0) mods |= ModifierKeys.Control;
                if ((GetKeyState(0x10) & 0x8000) != 0) mods |= ModifierKeys.Shift;
                if ((GetKeyState(0x12) & 0x8000) != 0) mods |= ModifierKeys.Alt;
                ViewportKeyDown?.Invoke(key, mods);
                handled = true;
                return IntPtr.Zero;
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private void HandleDropFiles(IntPtr hDrop)
    {
        try
        {
            uint count = DragQueryFile(hDrop, 0xFFFFFFFF, null, 0);
            if (count == 0) return;
            var paths = new string[count];
            var sb = new StringBuilder(1024);
            for (uint i = 0; i < count; i++)
            {
                sb.Clear();
                DragQueryFile(hDrop, i, sb, sb.Capacity);
                paths[i] = sb.ToString();
            }
            FilesDropped?.Invoke(paths);
        }
        finally
        {
            DragFinish(hDrop);
        }
    }

    private ViewportPointerEvent MakePointerEvent(IntPtr lParam, MouseButton? btn, int wheel)
    {
        long lp = lParam.ToInt64();
        int x = (short)(lp & 0xFFFF);
        int y = (short)((lp >> 16) & 0xFFFF);
        return MakePointerEventFromPoint(x, y, btn, wheel);
    }

    private ViewportPointerEvent MakePointerEventFromPoint(int x, int y, MouseButton? btn, int wheel)
    {
        bool shift = (GetKeyState(0x10) & 0x8000) != 0;
        bool ctrl = (GetKeyState(0x11) & 0x8000) != 0;
        bool alt = (GetKeyState(0x12) & 0x8000) != 0;
        return new ViewportPointerEvent(
            new Vector2(x, y), _pixelWidth, _pixelHeight, btn,
            _leftDown, _rightDown, _middleDown, shift, ctrl, alt, wheel);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr hwndParent, IntPtr menu, IntPtr hInstance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern bool ValidateRect(IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref POINT lpPoint);

    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(IntPtr hwnd, bool fAccept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, int cch);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr hDrop);
}
