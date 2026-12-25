using System.Numerics;
using System.Windows;
using PmxStudio.App.Controls;
using PmxStudio.App.Input;
using PmxStudio.App.ViewModels;
using PmxStudio.Rendering.Camera;
using PmxStudio.Rendering.D3D;

namespace PmxStudio.App.Windows;

public partial class PopoutViewportWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ViewportRenderer _renderer;
    private Vector2 _lastMouse;
    private bool _dragging;

    public PopoutViewportWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _renderer = new ViewportRenderer(vm.DeviceManager);

        var bounds = vm.Document.ComputeBounds();
        _renderer.Camera.FocusBounds(bounds.Center, bounds.Radius);

        PopoutHost.SceneProvider = () => _vm.GpuScene;
        PopoutHost.AnimationProvider = () => _vm.Animation;
        PopoutHost.BeforeRenderTick = _ => _vm.SyncRendererOptions(_renderer);
        PopoutHost.AttachRenderer(_renderer);

        PopoutHost.PointerDown += OnPointerDown;
        PopoutHost.PointerMove += OnPointerMove;
        PopoutHost.PointerUp += _ => _dragging = false;
        PopoutHost.PointerCaptureLost += () => _dragging = false;
        PopoutHost.PointerWheel += e => _renderer.Camera.Zoom(e.WheelDelta);
        PreviewMouseWheel += (_, e) =>
        {
            if (PopoutHost.IsCursorOverViewport())
            {
                PopoutHost.DispatchExternalWheel(e.Delta);
                e.Handled = true;
            }
        };
        PopoutHost.FpsUpdated += fps => Dispatcher.BeginInvoke(() => PopoutFpsText.Text = $"FPS: {fps:F0}");

        Closed += (_, _) => _renderer.Dispose();
    }

    private void OnPointerDown(ViewportPointerEvent e)
    {
        _lastMouse = e.PixelPos;
        _dragging = KeymapService.ResolveCameraDrag(_vm.ActiveKeymap, WorkspaceMode.View, e) != CameraDragAction.None;
    }

    private void OnPointerMove(ViewportPointerEvent e)
    {
        if (!_dragging) return;
        Vector2 delta = e.PixelPos - _lastMouse;
        _lastMouse = e.PixelPos;
        var action = KeymapService.ResolveCameraDrag(_vm.ActiveKeymap, WorkspaceMode.View, e);
        if (action == CameraDragAction.Orbit) _renderer.Camera.Orbit(delta.X, delta.Y);
        else if (action == CameraDragAction.Pan) _renderer.Camera.Pan(delta.X, delta.Y, e.ViewportHeight);
    }

    private void PresetFront_Click(object sender, RoutedEventArgs e) => _renderer.Camera.ApplyPreset(CameraPreset.Front);
    private void PresetBack_Click(object sender, RoutedEventArgs e) => _renderer.Camera.ApplyPreset(CameraPreset.Back);
    private void PresetLeft_Click(object sender, RoutedEventArgs e) => _renderer.Camera.ApplyPreset(CameraPreset.Left);
    private void PresetRight_Click(object sender, RoutedEventArgs e) => _renderer.Camera.ApplyPreset(CameraPreset.Right);
    private void PresetTop_Click(object sender, RoutedEventArgs e) => _renderer.Camera.ApplyPreset(CameraPreset.Top);
    private void PresetReset_Click(object sender, RoutedEventArgs e)
    {
        var b = _vm.Document.ComputeBounds();
        _renderer.Camera.ApplyPreset(CameraPreset.Reset, b.Center, b.Radius);
    }
}
