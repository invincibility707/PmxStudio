using System.Globalization;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PmxStudio.Animation;
using PmxStudio.App.Controls;
using PmxStudio.App.Input;
using PmxStudio.App.ViewModels;
using PmxStudio.Core.IO;
using PmxStudio.Core.Models;
using PmxStudio.Core.Tools;
using PmxStudio.Core.Undo;
using PmxStudio.Rendering.Camera;
using PmxStudio.Rendering.D3D;
using PmxStudio.Rendering.Interaction;
using PmxStudio.Rendering.Picking;

namespace PmxStudio.App.Windows;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ViewportRenderer _renderer;
    private readonly List<PopoutViewportWindow> _popouts = [];
    private readonly CheckBox[] _rbMaskBoxes = new CheckBox[16];
    private bool _suppressInspectorEvents;

    // Interactive viewport state
    private Vector2 _lastMouse;
    private Vector2 _dragStartPos;
    private bool _isCameraDragging;
    private bool _viewClickCandidate;
    private bool _isBoxSelecting;
    private bool _isLassoSelecting;
    private bool _suppressToolbarComboEvents;
    private bool _isDraggingAlphaSlider;
    private float _matAlphaBeforeDrag = 1f;
    private int _gizmoEditRigTargetKind; // 0=none, 1=bone, 2=rb, 3=joint
    private int _gizmoEditRigTargetIndex = -1;
    private int _gizmoPoseBoneIndex = -1;
    private readonly List<Vector2> _lassoPoints = [];
    private Vector2 _currentCursor;

    // Gizmo drag undo capture
    private PmxVertex[]? _gizmoBeforeVertices;
    private int[]? _gizmoVertexIndices;
    private Vector3 _gizmoBeforeObjPos;
    private Quaternion _gizmoBeforeBoneRot;
    private Vector3 _gizmoBeforeBoneTrans;

    public MainWindow(string? initialFile = null)
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        BuildRigidBodyMaskGrid();

        // Reliable Slider thumb drag undo hooks (works even when releasing mouse outside slider!)
        MatAlphaSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(MatAlphaSlider_DragStarted));
        MatAlphaSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(MatAlphaSlider_DragCompleted));

        _renderer = new ViewportRenderer(_vm.DeviceManager);
        MainViewportHost.SceneProvider = () => _vm.GpuScene;
        MainViewportHost.AnimationProvider = () => _vm.Animation;
        MainViewportHost.OverlayProvider = BuildOverlayInput;
        MainViewportHost.BeforeRenderTick = dt =>
        {
            _vm.TickAnimation(dt);
            _vm.SyncRendererOptions(_renderer);
        };
        MainViewportHost.AttachRenderer(_renderer);

        MainViewportHost.PointerDown += OnViewportPointerDown;
        MainViewportHost.PointerMove += OnViewportPointerMove;
        MainViewportHost.PointerUp += OnViewportPointerUp;
        MainViewportHost.PointerCaptureLost += OnViewportCaptureLost;
        MainViewportHost.PointerWheel += OnViewportPointerWheel;
        MainViewportHost.FilesDropped += OnFilesDropped;
        MainViewportHost.ViewportKeyDown += (k, m) => HandleShortcutKey(k, m);
        MainViewportHost.FpsUpdated += fps => Dispatcher.BeginInvoke(() => _vm.FpsText = $"FPS: {fps:F0}");

        // Route mouse wheel to the 3D viewport whenever the cursor hovers over it (regardless of keyboard focus!)
        PreviewMouseWheel += (_, e) =>
        {
            if (MainViewportHost.IsCursorOverViewport())
            {
                MainViewportHost.DispatchExternalWheel(e.Delta);
                e.Handled = true;
            }
        };

        _vm.ModelReloaded += OnModelReloaded;
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(MainViewModel.SelectedMaterial)
                or nameof(MainViewModel.SelectedBone)
                or nameof(MainViewModel.SelectedRigidBody)
                or nameof(MainViewModel.SelectedJoint))
            {
                RefreshInspectors();
            }
            if (args.PropertyName == nameof(MainViewModel.ActiveWorkspace))
            {
                UpdateModeButtonHighlights();
            }
            if (args.PropertyName is nameof(MainViewModel.ActiveRenderMode)
                or nameof(MainViewModel.SelectionShape)
                or nameof(MainViewModel.ActiveKeymap)
                or nameof(MainViewModel.BrushMode))
            {
                SyncToolbarCombosFromVm();
            }
        };
        _vm.Undo.HistoryChanged += _ => Dispatcher.BeginInvoke(RefreshInspectors);

        Loaded += (_, _) =>
        {
            UpdateModeButtonHighlights();
            RefreshInspectors();

            if (!string.IsNullOrEmpty(initialFile) && File.Exists(initialFile))
            {
                LoadPath(initialFile);
            }
            else
            {
                string? backup = _vm.AutoSave.FindRecoverableBackup();
                if (!string.IsNullOrEmpty(backup))
                {
                    var ans = MessageBox.Show(
                        $"检测到上次异常退出前的自动备份文件:\n{Path.GetFileName(backup)}\n\n是否立即恢复？",
                        "PmxStudio 崩溃恢复", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (ans == MessageBoxResult.Yes)
                        _vm.OpenPmxFile(backup);
                }
            }
        };

        Closing += (_, e) =>
        {
            if (_vm.Document.IsDirty)
            {
                var ans = MessageBox.Show("当前模型有未保存修改，是否先保存再退出？", "PmxStudio", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (ans == MessageBoxResult.Cancel) { e.Cancel = true; return; }
                if (ans == MessageBoxResult.Yes) MenuSave_Click(this, new RoutedEventArgs());
            }

            foreach (var p in _popouts.ToArray()) p.Close();
            _renderer.Dispose();
            _vm.Dispose();
        };
    }

    private void BuildRigidBodyMaskGrid()
    {
        RbMaskGrid.Children.Clear();
        for (int i = 0; i < 16; i++)
        {
            var cb = new CheckBox { Content = $"组{i}", FontSize = 11, Margin = new Thickness(2) };
            cb.Click += RbPropChanged;
            _rbMaskBoxes[i] = cb;
            RbMaskGrid.Children.Add(cb);
        }
    }

    private void OnModelReloaded()
    {
        var bounds = _vm.Document.ComputeBounds();
        _renderer.Camera.ApplyPreset(CameraPreset.Reset, bounds.Center, bounds.Radius);
        RefreshInspectors();
    }

    private ViewportOverlayInput BuildOverlayInput() => new()
    {
        SelectedVertices = _vm.SelectedVertices,
        Gizmo = _vm.Gizmo,
        ShowBoxSelect = _isBoxSelecting,
        BoxStart = _dragStartPos,
        BoxEnd = _currentCursor,
        LassoPoints = _isLassoSelecting ? _lassoPoints : null,
        ShowBrushCursor = _vm.ActiveWorkspace == WorkspaceMode.WeightPaint,
        BrushCursorPos = _currentCursor,
        BrushRadiusPx = _vm.BrushRadius
    };

    // === Viewport Mouse Interaction ===

    private void OnViewportCaptureLost()
    {
        _isCameraDragging = false;
        _viewClickCandidate = false;
        _isBoxSelecting = false;
        _isLassoSelecting = false;
        _lassoPoints.Clear();
    }

    private void OnViewportPointerDown(ViewportPointerEvent e)
    {
        _lastMouse = e.PixelPos;
        _currentCursor = e.PixelPos;
        _dragStartPos = e.PixelPos;
        _viewClickCandidate = false;

        // 1. Camera orbit / pan (in View mode: Left OR Right drag rotates; in Edit modes: Right/Middle rotates)
        if (KeymapService.ResolveCameraDrag(_vm.ActiveKeymap, _vm.ActiveWorkspace, e) != CameraDragAction.None)
        {
            _isCameraDragging = true;
            _viewClickCandidate = _vm.ActiveWorkspace == WorkspaceMode.View && e.Button == MouseButton.Left;
            return;
        }

        if (e.Button != MouseButton.Left) return;

        // 2. Weight Paint mode (PE-style hotkeys: Shift+Click pick bone, Ctrl+Click pick weight, Drag paint)
        if (_vm.ActiveWorkspace == WorkspaceMode.WeightPaint)
        {
            if (e.Shift)
            {
                int boneIdx = SpatialPicker.PickBone(_renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight, _vm.Document);
                if (boneIdx >= 0)
                {
                    _vm.SelectedBone = _vm.FlatBones.FirstOrDefault(b => b.Index == boneIdx);
                    _vm.WeightBrush.ActiveBoneIndex = boneIdx;
                    _vm.StatusMessage = $"已吸取权重目标骨骼: [{boneIdx}] {_vm.Document.Bones[boneIdx].Name}";
                }
                return;
            }
            if (e.Ctrl)
            {
                var ray = _renderer.Camera.ScreenPointToRay(e.PixelPos.X, e.PixelPos.Y, e.ViewportWidth, e.ViewportHeight);
                if (_vm.Picker.TryPickMesh(ray, _vm.Document, out var hit) && (uint)hit.NearestVertexIndex < (uint)_vm.Document.Vertices.Length)
                {
                    float w = _vm.Document.Vertices[hit.NearestVertexIndex].GetWeightForBone(_vm.WeightBrush.ActiveBoneIndex);
                    _vm.BrushTargetWeight = w;
                    _vm.StatusMessage = $"已吸取顶点 #{hit.NearestVertexIndex} 权重值: {w:F3}";
                }
                return;
            }

            _vm.WeightBrush.FrontFacingOnly = _vm.FrontVerticesOnly;
            _vm.WeightBrush.BeginStroke(_vm.Document);
            if (_vm.WeightBrush.ApplyAt(_vm.Document, _renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight))
                _vm.RefreshVerticesGpuOnly();
            return;
        }

        // 3. 3D Transform Gizmo hit test
        if (_vm.ShowGizmo && _vm.Gizmo.Visible && _vm.Gizmo.BeginDrag(_renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight))
        {
            CaptureBeforeGizmoDrag();
            return;
        }

        // 4. TransformView bone picking
        if (_vm.ActiveWorkspace == WorkspaceMode.TransformView)
        {
            int bi = SpatialPicker.PickBone(_renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight, _vm.Document, _vm.Animation.BoneWorldMatrices);
            if (bi >= 0)
            {
                _vm.SelectedBone = _vm.FlatBones.FirstOrDefault(b => b.Index == bi);
                _vm.StatusMessage = $"TransformView 选中骨骼: [{bi}] {_vm.Document.Bones[bi].Name} (拖动 Gizmo 摆 Pose)";
            }
            return;
        }

        // 5. Rig Edit picking (Bone / RigidBody / Joint)
        if (_vm.ActiveWorkspace == WorkspaceMode.EditRig)
        {
            if (_vm.ShowJoints)
            {
                int ji = SpatialPicker.PickJoint(_renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight, _vm.Document);
                if (ji >= 0) { _vm.SelectedJoint = _vm.Joints.FirstOrDefault(j => j.Index == ji); return; }
            }
            if (_vm.ShowRigidBodies)
            {
                int ri = SpatialPicker.PickRigidBody(_renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight, _vm.Document);
                if (ri >= 0) { _vm.SelectedRigidBody = _vm.RigidBodies.FirstOrDefault(r => r.Index == ri); return; }
            }
            int bi = SpatialPicker.PickBone(_renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight, _vm.Document);
            if (bi >= 0) { _vm.SelectedBone = _vm.FlatBones.FirstOrDefault(b => b.Index == bi); return; }
        }

        // 6. Mesh selection (Click / Box / Lasso)
        if (_vm.ActiveWorkspace == WorkspaceMode.EditMesh)
        {
            if (_vm.SelectionShape == SelectionToolShape.Box)
            {
                _isBoxSelecting = true;
                return;
            }
            if (_vm.SelectionShape == SelectionToolShape.Lasso)
            {
                _isLassoSelecting = true;
                _lassoPoints.Clear();
                _lassoPoints.Add(e.PixelPos);
                return;
            }
        }

        // Default left-click raycast: pick material & vertex
        var pickRay = _renderer.Camera.ScreenPointToRay(e.PixelPos.X, e.PixelPos.Y, e.ViewportWidth, e.ViewportHeight);
        if (_vm.Picker.TryPickMesh(pickRay, _vm.Document, out var meshHit))
        {
            if (_vm.ActiveWorkspace == WorkspaceMode.EditMesh)
            {
                _vm.SaveSelectionSnapshotForCtrlQ();
                if (!e.Shift && !e.Ctrl) _vm.SelectedVertices.Clear();
                if (e.Ctrl) _vm.SelectedVertices.Remove(meshHit.NearestVertexIndex);
                else _vm.SelectedVertices.Add(meshHit.NearestVertexIndex);
                _vm.UpdateGizmoPivot();
            }

            if (meshHit.MaterialIndex >= 0)
            {
                var matRow = _vm.Materials.FirstOrDefault(m => m.Index == meshHit.MaterialIndex);
                if (matRow != null) _vm.SelectedMaterial = matRow;
                _vm.StatusMessage = $"拾取材质 [{meshHit.MaterialIndex}] {_vm.Document.Materials[meshHit.MaterialIndex].Name} · 最近顶点 #{meshHit.NearestVertexIndex}";
            }
        }
    }

    private void OnViewportPointerMove(ViewportPointerEvent e)
    {
        Vector2 delta = e.PixelPos - _lastMouse;
        _lastMouse = e.PixelPos;
        _currentCursor = e.PixelPos;

        if (_isCameraDragging)
        {
            if (_viewClickCandidate && Vector2.Distance(_dragStartPos, e.PixelPos) > 4f)
                _viewClickCandidate = false;

            var action = KeymapService.ResolveCameraDrag(_vm.ActiveKeymap, _vm.ActiveWorkspace, e);
            if (action == CameraDragAction.Orbit) _renderer.Camera.Orbit(delta.X, delta.Y);
            else if (action == CameraDragAction.Pan) _renderer.Camera.Pan(delta.X, delta.Y, e.ViewportHeight);
            return;
        }

        if (_vm.WeightBrush.IsStroking)
        {
            if (_vm.WeightBrush.ApplyAt(_vm.Document, _renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight))
                _vm.RefreshVerticesGpuOnly();
            return;
        }

        if (_vm.Gizmo.IsDragging)
        {
            var (tDelta, rDelta, sDelta) = _vm.Gizmo.UpdateDrag(_renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight);
            ApplyGizmoTransformPreview(tDelta, rDelta, sDelta);
            return;
        }

        if (_isLassoSelecting)
        {
            if (_lassoPoints.Count == 0 || Vector2.DistanceSquared(_lassoPoints[^1], e.PixelPos) > 16f)
                _lassoPoints.Add(e.PixelPos);
            return;
        }

        if (!_isBoxSelecting && _vm.ShowGizmo && _vm.Gizmo.Visible)
        {
            _vm.Gizmo.HitTest(_renderer.Camera, e.PixelPos, e.ViewportWidth, e.ViewportHeight);
        }
    }

    private void OnViewportPointerUp(ViewportPointerEvent e)
    {
        bool wasClickPick = _isCameraDragging && _viewClickCandidate && Vector2.Distance(_dragStartPos, e.PixelPos) <= 4f;
        _isCameraDragging = false;
        _viewClickCandidate = false;

        if (wasClickPick)
        {
            var ray = _renderer.Camera.ScreenPointToRay(e.PixelPos.X, e.PixelPos.Y, e.ViewportWidth, e.ViewportHeight);
            if (_vm.Picker.TryPickMesh(ray, _vm.Document, out var meshHit) && meshHit.MaterialIndex >= 0)
            {
                var matRow = _vm.Materials.FirstOrDefault(m => m.Index == meshHit.MaterialIndex);
                if (matRow != null) _vm.SelectedMaterial = matRow;
                _vm.StatusMessage = $"拾取材质 [{meshHit.MaterialIndex}] {_vm.Document.Materials[meshHit.MaterialIndex].Name} · 最近顶点 #{meshHit.NearestVertexIndex}";
            }
            return;
        }

        if (_vm.WeightBrush.IsStroking)
        {
            var cmd = _vm.WeightBrush.EndStroke(_vm.Document);
            if (cmd != null)
            {
                _vm.Undo.PushAlreadyExecuted(cmd);
                _vm.StatusMessage = cmd.Description;
            }
            return;
        }

        if (_vm.Gizmo.IsDragging)
        {
            CommitGizmoDragUndo();
            _vm.Gizmo.EndDrag();
            return;
        }

        if (_isBoxSelecting)
        {
            _isBoxSelecting = false;
            Vector2 min = Vector2.Min(_dragStartPos, e.PixelPos);
            Vector2 max = Vector2.Max(_dragStartPos, e.PixelPos);
            if (Vector2.Distance(min, max) < 4f) return;

            _vm.SaveSelectionSnapshotForCtrlQ();
            var picked = SpatialPicker.SelectVerticesInRect(_renderer.Camera, min, max, e.ViewportWidth, e.ViewportHeight, _vm.Document, _vm.FrontVerticesOnly);
            ApplyVertexSelectionSet(picked, e.Shift, e.Ctrl);
            return;
        }

        if (_isLassoSelecting)
        {
            _isLassoSelecting = false;
            if (_lassoPoints.Count >= 3)
            {
                _vm.SaveSelectionSnapshotForCtrlQ();
                var picked = SpatialPicker.SelectVerticesInLasso(_renderer.Camera, _lassoPoints, e.ViewportWidth, e.ViewportHeight, _vm.Document, _vm.FrontVerticesOnly);
                ApplyVertexSelectionSet(picked, e.Shift, e.Ctrl);
            }
            _lassoPoints.Clear();
        }
    }

    private void OnViewportPointerWheel(ViewportPointerEvent e)
    {
        // PE Weight Paint hotkey: Alt + Wheel dynamically adjusts brush radius!
        if (_vm.ActiveWorkspace == WorkspaceMode.WeightPaint && e.Alt)
        {
            _vm.BrushRadius = Math.Clamp(_vm.BrushRadius + (e.WheelDelta > 0 ? 6f : -6f), 8f, 220f);
            return;
        }
        _renderer.Camera.Zoom(e.WheelDelta);
    }

    private void ApplyVertexSelectionSet(HashSet<int> picked, bool add, bool subtract)
    {
        if (!add && !subtract) _vm.SelectedVertices.Clear();
        if (subtract) _vm.SelectedVertices.ExceptWith(picked);
        else _vm.SelectedVertices.UnionWith(picked);
        _vm.UpdateGizmoPivot();
        _vm.StatusMessage = $"已选中 {_vm.SelectedVertices.Count:N0} 个顶点（按 Ctrl+Q 可恢复上次选区）";
    }

    private void CaptureBeforeGizmoDrag()
    {
        _gizmoBeforeVertices = null;
        _gizmoVertexIndices = null;
        _gizmoEditRigTargetKind = 0;
        _gizmoEditRigTargetIndex = -1;
        _gizmoPoseBoneIndex = -1;

        if (_vm.ActiveWorkspace == WorkspaceMode.TransformView && _vm.SelectedBone != null)
        {
            _gizmoPoseBoneIndex = _vm.SelectedBone.Index;
            var (t, r) = _vm.Animation.GetUserBoneTransform(_gizmoPoseBoneIndex);
            _gizmoBeforeBoneTrans = t;
            _gizmoBeforeBoneRot = r;
            return;
        }

        if (_vm.SelectedVertices.Count > 0)
        {
            _gizmoVertexIndices = _vm.SelectedVertices.ToArray();
            _gizmoBeforeVertices = _gizmoVertexIndices.Select(i => _vm.Document.Vertices[i]).ToArray();
            return;
        }

        if (_vm.ActiveWorkspace == WorkspaceMode.EditRig)
        {
            if (_vm.SelectedRigidBody != null && _vm.ShowRigidBodies && (uint)_vm.SelectedRigidBody.Index < (uint)_vm.Document.RigidBodies.Count)
            {
                _gizmoEditRigTargetKind = 2;
                _gizmoEditRigTargetIndex = _vm.SelectedRigidBody.Index;
                _gizmoBeforeObjPos = _vm.Document.RigidBodies[_gizmoEditRigTargetIndex].Position;
            }
            else if (_vm.SelectedJoint != null && _vm.ShowJoints && (uint)_vm.SelectedJoint.Index < (uint)_vm.Document.Joints.Count)
            {
                _gizmoEditRigTargetKind = 3;
                _gizmoEditRigTargetIndex = _vm.SelectedJoint.Index;
                _gizmoBeforeObjPos = _vm.Document.Joints[_gizmoEditRigTargetIndex].Position;
            }
            else if (_vm.SelectedBone != null && (uint)_vm.SelectedBone.Index < (uint)_vm.Document.Bones.Count)
            {
                _gizmoEditRigTargetKind = 1;
                _gizmoEditRigTargetIndex = _vm.SelectedBone.Index;
                _gizmoBeforeObjPos = _vm.Document.Bones[_gizmoEditRigTargetIndex].Position;
            }
        }
    }

    private void ApplyGizmoTransformPreview(Vector3 tDelta, Quaternion rDelta, Vector3 sDelta)
    {
        if (_gizmoPoseBoneIndex >= 0 && _vm.ActiveWorkspace == WorkspaceMode.TransformView)
        {
            if (_vm.Gizmo.Mode == GizmoMode.Translate)
                _vm.Animation.SetUserBoneTransform(_gizmoPoseBoneIndex, _gizmoBeforeBoneTrans + tDelta, _gizmoBeforeBoneRot);
            else if (_vm.Gizmo.Mode == GizmoMode.Rotate)
                _vm.Animation.SetUserBoneTransform(_gizmoPoseBoneIndex, _gizmoBeforeBoneTrans, MmdMath.SafeNormalize(_gizmoBeforeBoneRot * rDelta));
            _vm.Animation.Update(0f);
            _vm.UpdateGizmoPivot();
            return;
        }

        if (_gizmoVertexIndices != null && _gizmoBeforeVertices != null)
        {
            Vector3 pivot = _vm.Gizmo.Pivot;
            for (int i = 0; i < _gizmoVertexIndices.Length; i++)
            {
                int vi = _gizmoVertexIndices[i];
                PmxVertex orig = _gizmoBeforeVertices[i];
                Vector3 rel = orig.Position - pivot;
                Vector3 nextPos = _vm.Gizmo.Mode switch
                {
                    GizmoMode.Translate => orig.Position + tDelta,
                    GizmoMode.Rotate => pivot + Vector3.Transform(rel, rDelta),
                    GizmoMode.Scale => pivot + new Vector3(rel.X * sDelta.X, rel.Y * sDelta.Y, rel.Z * sDelta.Z),
                    _ => orig.Position
                };
                _vm.Document.Vertices[vi].Position = nextPos;
                if (_vm.Gizmo.Mode == GizmoMode.Rotate)
                    _vm.Document.Vertices[vi].Normal = MmdMath.SafeNormalize(Vector3.Transform(orig.Normal, rDelta), Vector3.UnitY);
            }
            _vm.GpuScene.RefreshVertices();
            return;
        }

        if (_gizmoEditRigTargetKind > 0 && _gizmoEditRigTargetIndex >= 0)
        {
            Vector3 nextPos = _gizmoBeforeObjPos + tDelta;
            if (_gizmoEditRigTargetKind == 1 && (uint)_gizmoEditRigTargetIndex < (uint)_vm.Document.Bones.Count)
                _vm.Document.Bones[_gizmoEditRigTargetIndex].Position = nextPos;
            else if (_gizmoEditRigTargetKind == 2 && (uint)_gizmoEditRigTargetIndex < (uint)_vm.Document.RigidBodies.Count)
                _vm.Document.RigidBodies[_gizmoEditRigTargetIndex].Position = nextPos;
            else if (_gizmoEditRigTargetKind == 3 && (uint)_gizmoEditRigTargetIndex < (uint)_vm.Document.Joints.Count)
                _vm.Document.Joints[_gizmoEditRigTargetIndex].Position = nextPos;
            _vm.Document.IsDirty = true;
            _vm.UpdateGizmoPivot();
            RefreshInspectors();
        }
    }

    private void CommitGizmoDragUndo()
    {
        if (_gizmoPoseBoneIndex >= 0)
        {
            var (afterT, afterR) = _vm.Animation.GetUserBoneTransform(_gizmoPoseBoneIndex);
            _vm.CommitTransformPoseEdit(_gizmoPoseBoneIndex, _gizmoBeforeBoneTrans, _gizmoBeforeBoneRot, afterT, afterR);
            _gizmoPoseBoneIndex = -1;
            return;
        }

        if (_gizmoVertexIndices != null && _gizmoBeforeVertices != null)
        {
            var after = _gizmoVertexIndices.Select(i => _vm.Document.Vertices[i]).ToArray();
            bool moved = false;
            for (int i = 0; i < after.Length; i++)
            {
                if (Vector3.DistanceSquared(_gizmoBeforeVertices[i].Position, after[i].Position) > 1e-8f)
                {
                    moved = true;
                    break;
                }
            }
            if (moved)
            {
                _vm.Undo.PushAlreadyExecuted(new VertexDeltaCommand(
                    _vm.Document, $"3D Gizmo {_vm.Gizmo.Mode} ({_gizmoVertexIndices.Length}点)",
                    _gizmoVertexIndices, _gizmoBeforeVertices, after));
                _vm.RefreshVerticesGpuOnly();
                _ = _vm.Picker.BuildAsync(_vm.Document);
            }
        }
        else if (_gizmoEditRigTargetKind > 0 && _gizmoEditRigTargetIndex >= 0)
        {
            if (_gizmoEditRigTargetKind == 1 && (uint)_gizmoEditRigTargetIndex < (uint)_vm.Document.Bones.Count)
            {
                var after = _vm.Document.Bones[_gizmoEditRigTargetIndex].Clone();
                _vm.Document.Bones[_gizmoEditRigTargetIndex].Position = _gizmoBeforeObjPos;
                _vm.CommitBoneEdit(_gizmoEditRigTargetIndex, after, "3D 移动骨骼");
            }
            else if (_gizmoEditRigTargetKind == 2 && (uint)_gizmoEditRigTargetIndex < (uint)_vm.Document.RigidBodies.Count)
            {
                var after = _vm.Document.RigidBodies[_gizmoEditRigTargetIndex].Clone();
                _vm.Document.RigidBodies[_gizmoEditRigTargetIndex].Position = _gizmoBeforeObjPos;
                _vm.CommitRigidBodyEdit(_gizmoEditRigTargetIndex, after, "3D 移动刚体");
            }
            else if (_gizmoEditRigTargetKind == 3 && (uint)_gizmoEditRigTargetIndex < (uint)_vm.Document.Joints.Count)
            {
                var after = _vm.Document.Joints[_gizmoEditRigTargetIndex].Clone();
                _vm.Document.Joints[_gizmoEditRigTargetIndex].Position = _gizmoBeforeObjPos;
                _vm.CommitJointEdit(_gizmoEditRigTargetIndex, after, "3D 移动 Joint");
            }
        }

        _gizmoBeforeVertices = null;
        _gizmoVertexIndices = null;
        _gizmoEditRigTargetKind = 0;
        _gizmoEditRigTargetIndex = -1;
    }

    // === Keyboard Shortcuts (PE Classic + Blender Modern) ===

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;

        if (Keyboard.FocusedElement is TextBox tb)
        {
            // Allow global Ctrl+Z / Ctrl+Y / Ctrl+S even when cursor sits in a TextBox that has no local text undo!
            if (ctrl && e.Key == Key.Z && !tb.CanUndo)
            {
                _vm.PerformUndo();
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.Y && !tb.CanRedo)
            {
                _vm.PerformRedo();
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.S)
            {
                Keyboard.ClearFocus();
                MenuSave_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Enter && !tb.AcceptsReturn)
            {
                // Commit inspector TextBox edits immediately on Enter
                Keyboard.ClearFocus();
                e.Handled = true;
                return;
            }
            return;
        }

        if (HandleShortcutKey(e.Key, mods))
            e.Handled = true;
    }

    private bool HandleShortcutKey(Key key, ModifierKeys mods)
    {
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;

        if (ctrl)
        {
            switch (key)
            {
                case Key.O: MenuOpenPmx_Click(this, new RoutedEventArgs()); return true;
                case Key.S: MenuSave_Click(this, new RoutedEventArgs()); return true;
                case Key.Z: _vm.PerformUndo(); return true;
                case Key.Y: _vm.PerformRedo(); return true;
                case Key.Q: _vm.RestorePreviousSelection(); return true;
                case Key.X: _vm.ExpandSelectionConnected(); return true;
                case Key.B: _vm.AverageSelectedNormals(); return true;
                case Key.W: _vm.CreateBoneAtSelectionCenter(); return true;
                case Key.M: _vm.AutoWeightByBoneAxis(); return true;
                case Key.R: MenuInvertSelection_Click(this, new RoutedEventArgs()); return true;
                case Key.P: _vm.EnablePhysics = !_vm.EnablePhysics; _vm.StatusMessage = $"实时物理模拟: {(_vm.EnablePhysics ? "开启" : "关闭")}"; return true;
                case Key.D1: MenuResetCamera_Click(this, new RoutedEventArgs()); return true;
                case Key.D2: MenuFocusVertices_Click(this, new RoutedEventArgs()); return true;
                case Key.D3: MenuFocusBone_Click(this, new RoutedEventArgs()); return true;
                case Key.Right: _vm.StepVmdFrame("1"); return true;
                case Key.Left: _vm.StepVmdFrame("-1"); return true;
            }
            return false;
        }

        if (shift && key == Key.Delete)
        {
            _vm.DeleteSelectedVertices();
            return true;
        }

        if (key == Key.Delete && _vm.ActiveWorkspace == WorkspaceMode.EditRig)
        {
            if (_vm.SelectedJoint != null && _vm.ShowJoints)
            {
                int ji = _vm.SelectedJoint.Index;
                _vm.ExecuteStructuralEdit($"删除 Joint #{ji}", doc => ModelingOperations.DeleteJoints(doc, [ji]));
                return true;
            }
            if (_vm.SelectedRigidBody != null && _vm.ShowRigidBodies)
            {
                int ri = _vm.SelectedRigidBody.Index;
                _vm.ExecuteStructuralEdit($"删除刚体 #{ri}", doc => ModelingOperations.DeleteRigidBodies(doc, [ri]));
                return true;
            }
            if (_vm.SelectedBone != null)
            {
                int bi = _vm.SelectedBone.Index;
                _vm.ExecuteStructuralEdit($"删除骨骼 #{bi}", doc => ModelingOperations.DeleteBones(doc, [bi]));
                return true;
            }
        }

        switch (key)
        {
            case Key.X: _vm.ShowVertices = !_vm.ShowVertices; return true;
            case Key.N: _vm.ShowNormals = !_vm.ShowNormals; return true;
            case Key.Z: _vm.FrontVerticesOnly = !_vm.FrontVerticesOnly; return true;
            case Key.W: _vm.WireframeOverlay = !_vm.WireframeOverlay; return true;
            case Key.B: _vm.ShowBones = !_vm.ShowBones; return true;
            case Key.D: _vm.ShowRigidBodies = !_vm.ShowRigidBodies; return true;
            case Key.J: _vm.ShowJoints = !_vm.ShowJoints; return true;
            case Key.O: _vm.IsOrthographic = !_vm.IsOrthographic; return true;
            case Key.H: _vm.ShowGizmo = !_vm.ShowGizmo; return true;
            case Key.M:
                _vm.ActiveRenderMode = (RenderMode)(((int)_vm.ActiveRenderMode + 1) % 8);
                return true;
            case Key.D1: _vm.SelectionShape = SelectionToolShape.Click; return true;
            case Key.D2: _vm.SelectionShape = SelectionToolShape.Box; return true;
            case Key.D3: _vm.SelectionShape = SelectionToolShape.Lasso; return true;
            case Key.G: _vm.ActiveGizmoMode = GizmoMode.Translate; return true;
            case Key.R: _vm.ActiveGizmoMode = GizmoMode.Rotate; return true;
            case Key.S: _vm.ActiveGizmoMode = GizmoMode.Scale; return true;
            case Key.F6: _vm.ActiveWorkspace = WorkspaceMode.WeightPaint; return true;
            case Key.F9: _vm.ActiveWorkspace = WorkspaceMode.TransformView; return true;
            case Key.Space:
                if (_vm.ActiveWorkspace == WorkspaceMode.TransformView) { _vm.ToggleVmdPlay(); return true; }
                return false;
            case Key.Escape:
                if (_vm.ActiveWorkspace == WorkspaceMode.TransformView) { _vm.ResetTransformPose(); return true; }
                return false;
            // Numpad Camera Presets (PE Classic!)
            case Key.NumPad0: _renderer.Camera.ApplyPreset(CameraPreset.Bottom); return true;
            case Key.NumPad2: _renderer.Camera.ApplyPreset(CameraPreset.Front); return true;
            case Key.NumPad4: _renderer.Camera.ApplyPreset(CameraPreset.Left); return true;
            case Key.NumPad5: _renderer.Camera.ApplyPreset(CameraPreset.Top); return true;
            case Key.NumPad6: _renderer.Camera.ApplyPreset(CameraPreset.Right); return true;
            case Key.NumPad8: _renderer.Camera.ApplyPreset(CameraPreset.Back); return true;
            case Key.NumPad9: MenuResetCamera_Click(this, new RoutedEventArgs()); return true;
            default: return false;
        }
    }

    // === Drag & Drop ===

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            OnFilesDropped(files);
    }

    private void OnFilesDropped(string[] files)
    {
        Dispatcher.BeginInvoke(() =>
        {
            foreach (string f in files) LoadPath(f);
        });
    }

    private void LoadPath(string path)
    {
        if (path.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase))
            _vm.OpenPmxFile(path);
        else if (path.EndsWith(".vmd", StringComparison.OrdinalIgnoreCase))
            _vm.OpenVmdFile(path);
    }

    // === Inspector Refresh & Two-Way Commit ===

    private void RefreshInspectors()
    {
        _suppressInspectorEvents = true;
        try
        {
            if (_vm.SelectedMaterial != null)
            {
                int mi = _vm.SelectedMaterial.Index;
                var m = (uint)mi < (uint)_vm.Document.Materials.Count ? _vm.Document.Materials[mi] : _vm.SelectedMaterial.Model;
                MatInspHeader.Text = $"[{mi}] {m.Name} ({m.FaceVertexCount / 3:N0} 面)";
                MatNameBox.Text = m.Name;
                MatDiffuseBox.Text = $"{m.Diffuse.X:F3}, {m.Diffuse.Y:F3}, {m.Diffuse.Z:F3}, {m.Diffuse.W:F3}";
                MatAlphaSlider.Value = Math.Clamp(m.Diffuse.W, 0f, 1f);
                MatAlphaText.Text = m.Diffuse.W.ToString("F2", CultureInfo.InvariantCulture);
                _matAlphaBeforeDrag = m.Diffuse.W;
                MatColorSwatch.Background = new SolidColorBrush(Color.FromArgb(
                    (byte)Math.Clamp((int)(m.Diffuse.W * 255f), 0, 255),
                    (byte)Math.Clamp((int)(m.Diffuse.X * 255f), 0, 255),
                    (byte)Math.Clamp((int)(m.Diffuse.Y * 255f), 0, 255),
                    (byte)Math.Clamp((int)(m.Diffuse.Z * 255f), 0, 255)));
                MatSphereCombo.SelectedIndex = Math.Clamp((int)m.SphereMode, 0, 3);
                MatSpecularBox.Text = $"{m.Specular.X:F3}, {m.Specular.Y:F3}, {m.Specular.Z:F3}, {m.SpecularPower:F1}";
                MatAmbientBox.Text = $"{m.Ambient.X:F3}, {m.Ambient.Y:F3}, {m.Ambient.Z:F3}";
                MatEdgeSizeBox.Text = m.EdgeSize.ToString("F2", CultureInfo.InvariantCulture);
                MatTextureBox.Text = _vm.SelectedMaterial.TextureName;
                MatFlagDoubleSided.IsChecked = (m.DrawFlags & PmxMaterialDrawFlags.DoubleSided) != 0;
                MatFlagEdge.IsChecked = (m.DrawFlags & PmxMaterialDrawFlags.DrawEdge) != 0;
                MatFlagGroundShadow.IsChecked = (m.DrawFlags & PmxMaterialDrawFlags.GroundShadow) != 0;
                MatFlagSelfShadow.IsChecked = (m.DrawFlags & PmxMaterialDrawFlags.SelfShadow) != 0;
            }

            if (_vm.SelectedBone != null)
            {
                int bi = _vm.SelectedBone.Index;
                var b = (uint)bi < (uint)_vm.Document.Bones.Count ? _vm.Document.Bones[bi] : _vm.SelectedBone.Model;
                BoneInspHeader.Text = $"[{bi}] {b.Name}";
                BoneNameBox.Text = b.Name;
                BonePosBox.Text = $"{b.Position.X:F3}, {b.Position.Y:F3}, {b.Position.Z:F3}";
                BoneParentBox.Text = $"{b.ParentBoneIndex}, {b.DeformHierarchy}";
                BoneMetaInfo.Text = $"标志: {b.Flags}" +
                    ((b.Flags & PmxBoneFlags.Ik) != 0 ? $"\nIK 目标:#{b.IkTargetBoneIndex} · 迭代:{b.IkLoopCount} · 链长:{b.IkLinks.Count}" : "") +
                    ((b.Flags & (PmxBoneFlags.AppendRotation | PmxBoneFlags.AppendMove)) != 0 ? $"\n付与亲:#{b.AppendParentIndex} · 比率:{b.AppendRatio:F2}" : "");
            }

            if (_vm.SelectedRigidBody != null)
            {
                int ri = _vm.SelectedRigidBody.Index;
                var r = (uint)ri < (uint)_vm.Document.RigidBodies.Count ? _vm.Document.RigidBodies[ri] : _vm.SelectedRigidBody.Model;
                RbInspHeader.Text = $"[{ri}] {r.Name} ({r.Shape})";
                RbPosBox.Text = $"{r.Position.X:F3}, {r.Position.Y:F3}, {r.Position.Z:F3}";
                RbSizeBox.Text = $"{r.Size.X:F3}, {r.Size.Y:F3}, {r.Size.Z:F3}";
                RbPhysBox.Text = $"{r.Mass:F2}, {r.LinearDamping:F2}, {r.AngularDamping:F2}";
                for (int i = 0; i < 16; i++)
                    _rbMaskBoxes[i].IsChecked = (r.CollisionMask & (1 << i)) != 0;
            }

            if (_vm.SelectedJoint != null)
            {
                int ji = _vm.SelectedJoint.Index;
                var j = (uint)ji < (uint)_vm.Document.Joints.Count ? _vm.Document.Joints[ji] : _vm.SelectedJoint.Model;
                JointInspHeader.Text = $"[{ji}] {j.Name} ({j.Type})";
                JointBodiesBox.Text = $"{j.RigidBodyA}, {j.RigidBodyB}";
                JointPosBox.Text = $"{j.Position.X:F3}, {j.Position.Y:F3}, {j.Position.Z:F3}";
                JointLimitsSummary.Text = $"移动限位: ({j.LinearLowerLimit.X:F2}~{j.LinearUpperLimit.X:F2}, {j.LinearLowerLimit.Y:F2}~{j.LinearUpperLimit.Y:F2}, {j.LinearLowerLimit.Z:F2}~{j.LinearUpperLimit.Z:F2})\n弹簧系数: 线({j.LinearSpring.X:F1},{j.LinearSpring.Y:F1},{j.LinearSpring.Z:F1}) 角({j.AngularSpring.X:F1},{j.AngularSpring.Y:F1},{j.AngularSpring.Z:F1})";
            }
        }
        finally
        {
            _suppressInspectorEvents = false;
        }
    }

    private void MatPropChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents || _vm.SelectedMaterial == null) return;
        int mi = _vm.SelectedMaterial.Index;
        if ((uint)mi >= (uint)_vm.Document.Materials.Count) return;

        var edited = _vm.Document.Materials[mi].Clone();
        edited.Name = MatNameBox.Text;
        if (TryParseFloats(MatDiffuseBox.Text, 4, out var d)) edited.Diffuse = new Vector4(d[0], d[1], d[2], d[3]);
        if (TryParseFloats(MatSpecularBox.Text, 4, out var sp)) { edited.Specular = new Vector3(sp[0], sp[1], sp[2]); edited.SpecularPower = sp[3]; }
        if (TryParseFloats(MatAmbientBox.Text, 3, out var am)) edited.Ambient = new Vector3(am[0], am[1], am[2]);
        if (float.TryParse(MatEdgeSizeBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float es)) edited.EdgeSize = es;
        if (MatSphereCombo.SelectedIndex >= 0) edited.SphereMode = (PmxSphereMode)MatSphereCombo.SelectedIndex;

        SetFlag(edited, PmxMaterialDrawFlags.DoubleSided, MatFlagDoubleSided.IsChecked == true);
        SetFlag(edited, PmxMaterialDrawFlags.DrawEdge, MatFlagEdge.IsChecked == true);
        SetFlag(edited, PmxMaterialDrawFlags.GroundShadow, MatFlagGroundShadow.IsChecked == true);
        SetFlag(edited, PmxMaterialDrawFlags.SelfShadow, MatFlagSelfShadow.IsChecked == true);

        _vm.CommitMaterialEdit(mi, edited);
        RefreshInspectors();
    }

    private void MatAlphaSlider_DragStarted(object sender, DragStartedEventArgs e)
    {
        _isDraggingAlphaSlider = true;
        if (_vm.SelectedMaterial != null && (uint)_vm.SelectedMaterial.Index < (uint)_vm.Document.Materials.Count)
            _matAlphaBeforeDrag = _vm.Document.Materials[_vm.SelectedMaterial.Index].Diffuse.W;
    }

    private void MatAlphaSlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDraggingAlphaSlider = false;
        CommitAlphaSliderChange();
    }

    private void MatAlphaSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressInspectorEvents || _vm.SelectedMaterial == null) return;
        int mi = _vm.SelectedMaterial.Index;
        if ((uint)mi >= (uint)_vm.Document.Materials.Count) return;

        float a = (float)e.NewValue;
        MatAlphaText.Text = a.ToString("F2", CultureInfo.InvariantCulture);

        if (_isDraggingAlphaSlider)
        {
            // Live GPU preview while dragging thumb; single Undo entry commits on DragCompleted
            var m = _vm.Document.Materials[mi];
            m.Diffuse = new Vector4(m.Diffuse.X, m.Diffuse.Y, m.Diffuse.Z, a);
            _vm.Animation.Morphs.IsDirty = true;
            _vm.Animation.Morphs.Evaluate();
        }
        else
        {
            // Direct track click or keyboard step commits Undo immediately
            CommitAlphaSliderChange();
        }
    }

    private void CommitAlphaSliderChange()
    {
        if (_suppressInspectorEvents || _vm.SelectedMaterial == null) return;
        int mi = _vm.SelectedMaterial.Index;
        if ((uint)mi >= (uint)_vm.Document.Materials.Count) return;

        float newAlpha = (float)MatAlphaSlider.Value;
        if (MathF.Abs(newAlpha - _matAlphaBeforeDrag) < 1e-4f) return;

        var after = _vm.Document.Materials[mi].Clone();
        after.Diffuse = new Vector4(after.Diffuse.X, after.Diffuse.Y, after.Diffuse.Z, newAlpha);

        // Ensure Document holds before-state so CommitMaterialEdit records exact before -> after delta
        var before = after.Clone();
        before.Diffuse = new Vector4(before.Diffuse.X, before.Diffuse.Y, before.Diffuse.Z, _matAlphaBeforeDrag);
        _vm.Document.Materials[mi] = before;

        _vm.CommitMaterialEdit(mi, after, "调整材质透明度");
        _matAlphaBeforeDrag = newAlpha;
        RefreshInspectors();
    }

    private void MatSphereCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressInspectorEvents || _vm.SelectedMaterial == null) return;
        MatPropChanged(sender, e);
    }

    private static void SetFlag(PmxMaterial m, PmxMaterialDrawFlags flag, bool on)
    {
        if (on) m.DrawFlags |= flag;
        else m.DrawFlags &= ~flag;
    }

    private void BonePropChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents || _vm.SelectedBone == null) return;
        int bi = _vm.SelectedBone.Index;
        if ((uint)bi >= (uint)_vm.Document.Bones.Count) return;
        var edited = _vm.Document.Bones[bi].Clone();
        edited.Name = BoneNameBox.Text;
        if (TryParseFloats(BonePosBox.Text, 3, out var p)) edited.Position = new Vector3(p[0], p[1], p[2]);
        var parts = BoneParentBox.Text.Split(',');
        if (parts.Length >= 1 && int.TryParse(parts[0].Trim(), out int parent)) edited.ParentBoneIndex = parent;
        if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out int hier)) edited.DeformHierarchy = hier;
        _vm.CommitBoneEdit(bi, edited);
    }

    private void RbPropChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents || _vm.SelectedRigidBody == null) return;
        int ri = _vm.SelectedRigidBody.Index;
        if ((uint)ri >= (uint)_vm.Document.RigidBodies.Count) return;
        var edited = _vm.Document.RigidBodies[ri].Clone();
        if (TryParseFloats(RbPosBox.Text, 3, out var p)) edited.Position = new Vector3(p[0], p[1], p[2]);
        if (TryParseFloats(RbSizeBox.Text, 3, out var s)) edited.Size = new Vector3(s[0], s[1], s[2]);
        if (TryParseFloats(RbPhysBox.Text, 3, out var ph)) { edited.Mass = ph[0]; edited.LinearDamping = ph[1]; edited.AngularDamping = ph[2]; }
        ushort mask = 0;
        for (int i = 0; i < 16; i++)
            if (_rbMaskBoxes[i].IsChecked == true) mask |= (ushort)(1 << i);
        edited.CollisionMask = mask;
        _vm.CommitRigidBodyEdit(ri, edited);
    }

    private void JointPropChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents || _vm.SelectedJoint == null) return;
        int ji = _vm.SelectedJoint.Index;
        if ((uint)ji >= (uint)_vm.Document.Joints.Count) return;
        var edited = _vm.Document.Joints[ji].Clone();
        var parts = JointBodiesBox.Text.Split(',');
        if (parts.Length >= 2 && int.TryParse(parts[0].Trim(), out int a) && int.TryParse(parts[1].Trim(), out int b))
        {
            edited.RigidBodyA = a;
            edited.RigidBodyB = b;
        }
        if (TryParseFloats(JointPosBox.Text, 3, out var p)) edited.Position = new Vector3(p[0], p[1], p[2]);
        _vm.CommitJointEdit(ji, edited);
    }

    private void SyncToolbarCombosFromVm()
    {
        _suppressToolbarComboEvents = true;
        try
        {
            if (RenderModeCombo != null) RenderModeCombo.SelectedIndex = (int)_vm.ActiveRenderMode;
            if (SelectShapeCombo != null) SelectShapeCombo.SelectedIndex = (int)_vm.SelectionShape;
            if (KeymapCombo != null) KeymapCombo.SelectedIndex = (int)_vm.ActiveKeymap;
            if (BrushModeCombo != null)
            {
                for (int i = 0; i < BrushModeCombo.Items.Count; i++)
                {
                    if (BrushModeCombo.Items[i] is ComboBoxItem cbi && int.TryParse(cbi.Tag?.ToString(), out int tag) && tag == (int)_vm.BrushMode)
                    {
                        BrushModeCombo.SelectedIndex = i;
                        break;
                    }
                }
            }
        }
        finally
        {
            _suppressToolbarComboEvents = false;
        }
    }

    private static bool TryParseFloats(string text, int count, out float[] values)
    {
        values = new float[count];
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < count) return false;
        for (int i = 0; i < count; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                return false;
        }
        return true;
    }

    // === Menu & Button Handlers ===

    private void MenuNew_Click(object sender, RoutedEventArgs e) => _vm.ExecuteStructuralEdit("新建空白模型", doc => doc.CopyFrom(PmxDocument.CreateEmpty()));

    private void MenuOpenPmx_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "PMX 模型文件 (*.pmx)|*.pmx|所有文件 (*.*)|*.*", Title = "打开 PMX 模型" };
        if (dlg.ShowDialog(this) == true) _vm.OpenPmxFile(dlg.FileName);
    }

    private void MenuSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_vm.Document.FilePath)) MenuSaveAs20_Click(sender, e);
        else _vm.SavePmxFile();
    }

    private void MenuSaveAs20_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "PMX 2.0 模型 (*.pmx)|*.pmx", FileName = Path.GetFileName(_vm.Document.FilePath ?? "model.pmx") };
        if (dlg.ShowDialog(this) == true) _vm.SavePmxFile(dlg.FileName, forcePmx21: false);
    }

    private void MenuSaveAs21_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "PMX 2.1 模型 (*.pmx)|*.pmx", FileName = Path.GetFileName(_vm.Document.FilePath ?? "model_21.pmx") };
        if (dlg.ShowDialog(this) == true) _vm.SavePmxFile(dlg.FileName, forcePmx21: true);
    }

    private void MenuOpenVmd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "VMD 动作文件 (*.vmd)|*.vmd|所有文件 (*.*)|*.*", Title = "载入 VMD 动作" };
        if (dlg.ShowDialog(this) == true) _vm.OpenVmdFile(dlg.FileName);
    }

    private void MenuExportScreenshot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "PNG 图片 (*.png)|*.png", FileName = "preview.png" };
        if (dlg.ShowDialog(this) != true) return;
        byte[] bgra = _renderer.RenderOffscreen(_vm.GpuScene, _vm.Animation, 1920, 1080);
        var bmp = BitmapSource.Create(1920, 1080, 96, 96, PixelFormats.Bgra32, null, bgra, 1920 * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(dlg.FileName);
        enc.Save(fs);
        _vm.StatusMessage = $"已导出 1920×1080 高清截图: {Path.GetFileName(dlg.FileName)}";
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e) => Close();
    private void MenuRestoreSelection_Click(object sender, RoutedEventArgs e) => _vm.RestorePreviousSelection();

    private void MenuInvertSelection_Click(object sender, RoutedEventArgs e)
    {
        _vm.SaveSelectionSnapshotForCtrlQ();
        var next = new HashSet<int>();
        for (int i = 0; i < _vm.Document.Vertices.Length; i++)
            if (!_vm.SelectedVertices.Contains(i)) next.Add(i);
        _vm.SelectedVertices.Clear();
        _vm.SelectedVertices.UnionWith(next);
        _vm.UpdateGizmoPivot();
        _vm.StatusMessage = $"已反选顶点（当前 {_vm.SelectedVertices.Count:N0} 点）";
    }

    private void MenuClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _vm.SaveSelectionSnapshotForCtrlQ();
        _vm.SelectedVertices.Clear();
        _vm.UpdateGizmoPivot();
    }

    private void MenuTransferWeightsExternal_Click(object sender, RoutedEventArgs e)
    {
        var targets = _vm.SelectedVertices.Count > 0
            ? (IReadOnlyCollection<int>)_vm.SelectedVertices.ToList()
            : (_vm.SelectedMaterial != null ? _vm.Document.GetVerticesInMaterial(_vm.SelectedMaterial.Index) : []);
        if (targets.Count == 0)
        {
            MessageBox.Show("请先在视口选中目标顶点，或在材质列表选中目标材质。", "权重转移", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog { Filter = "参考源 PMX 模型 (*.pmx)|*.pmx", Title = "选择权重来源 PMX 模型" };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var srcDoc = PmxReader.ReadFile(dlg.FileName);
            var srcVerts = Enumerable.Range(0, srcDoc.Vertices.Length).ToArray();
            int count = 0;
            _vm.ExecuteStructuralEdit($"跨模型权重转移 ({Path.GetFileName(dlg.FileName)})",
                doc => count = ModelingOperations.TransferWeights(doc, targets, srcDoc, srcVerts));
            _vm.StatusMessage = $"权重转移完成：已更新 {count:N0} 个目标顶点权重";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"权重转移失败: {ex.Message}", "PmxStudio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void MenuBatchRename_Click(object sender, RoutedEventArgs e)
    {
        var targets = _vm.MultiSelectedMaterialIndices.Count > 0
            ? _vm.MultiSelectedMaterialIndices.ToList()
            : (_vm.SelectedMaterial != null ? [_vm.SelectedMaterial.Index] : new List<int>());
        if (targets.Count == 0)
        {
            MessageBox.Show("请先在左侧材质列表中选中一个或多个材质。", "批量重命名", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Window
        {
            Title = $"批量重命名 ({targets.Count} 个材质)",
            Width = 360,
            Height = 255,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)FindResource("BgPanelBrush")
        };

        var prefixBox = new TextBox();
        var suffixBox = new TextBox();
        var findBox = new TextBox();
        var replaceBox = new TextBox();
        var okBtn = new Button { Content = "应用重命名", Style = (Style)FindResource("AccentButton"), Width = 100, IsDefault = true };
        var cancelBtn = new Button { Content = "取消", Width = 72, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        okBtn.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };

        var stack = new StackPanel { Margin = new Thickness(14) };
        stack.Children.Add(new TextBlock { Text = "添加前缀:", Margin = new Thickness(0, 0, 0, 2) });
        stack.Children.Add(prefixBox);
        stack.Children.Add(new TextBlock { Text = "添加后缀:", Margin = new Thickness(0, 6, 0, 2) });
        stack.Children.Add(suffixBox);
        stack.Children.Add(new TextBlock { Text = "查找文本:", Margin = new Thickness(0, 6, 0, 2) });
        stack.Children.Add(findBox);
        stack.Children.Add(new TextBlock { Text = "替换为:", Margin = new Thickness(0, 6, 0, 2) });
        stack.Children.Add(replaceBox);
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        btnRow.Children.Add(okBtn);
        btnRow.Children.Add(cancelBtn);
        stack.Children.Add(btnRow);
        dlg.Content = stack;

        if (dlg.ShowDialog() != true) return;
        string prefix = prefixBox.Text;
        string suffix = suffixBox.Text;
        string find = findBox.Text;
        string replace = replaceBox.Text;

        _vm.ExecuteStructuralEdit($"批量重命名 {targets.Count} 个材质", doc =>
        {
            var names = doc.Materials.Select(m => m.Name).ToList();
            ModelingOperations.BatchRename(names, targets, prefix, suffix, find, replace);
            for (int i = 0; i < doc.Materials.Count; i++) doc.Materials[i].Name = names[i];
        });
        _vm.StatusMessage = $"已完成 {targets.Count} 个材质批量重命名";
    }

    private void MenuRunDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        _vm.RunDiagnostics();
        _vm.SelectedRightTabIndex = 2;
    }

    private void MenuRelinkTextures_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择用于搜索缺失贴图的文件夹" };
        if (dlg.ShowDialog(this) != true) return;
        int fixedCount = 0;
        _vm.ExecuteStructuralEdit("批量重定位缺失贴图",
            doc => fixedCount = ModelDiagnostics.RelinkTexturesFromFolder(doc, dlg.FolderName),
            reloadTextures: true);
        _vm.StatusMessage = $"贴图重定位完成：成功找回 {fixedCount} 张缺失贴图";
    }

    private void BrowseMaterialTexture_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedMaterial == null) return;
        var dlg = new OpenFileDialog { Filter = "贴图文件 (*.png;*.jpg;*.bmp;*.tga;*.dds;*.spa;*.sph)|*.png;*.jpg;*.jpeg;*.bmp;*.tga;*.dds;*.spa;*.sph|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog(this) != true) return;

        string rel = !string.IsNullOrEmpty(_vm.Document.BaseDirectory)
            ? Path.GetRelativePath(_vm.Document.BaseDirectory, dlg.FileName)
            : dlg.FileName;
        int matIdx = _vm.SelectedMaterial.Index;
        _vm.ExecuteStructuralEdit($"更换材质贴图 [{_vm.SelectedMaterial.Name}]", doc =>
        {
            int idx = doc.Textures.IndexOf(rel);
            if (idx < 0) { idx = doc.Textures.Count; doc.Textures.Add(rel); }
            doc.Materials[matIdx].TextureIndex = idx;
        }, reloadTextures: true);
    }

    private void MenuPopoutViewport_Click(object sender, RoutedEventArgs e)
    {
        var pop = new PopoutViewportWindow(_vm) { Owner = this };
        pop.Closed += (_, _) => _popouts.Remove(pop);
        _popouts.Add(pop);
        pop.Show();
    }

    private void MenuResetCamera_Click(object sender, RoutedEventArgs e)
    {
        var b = _vm.Document.ComputeBounds();
        _renderer.Camera.ApplyPreset(CameraPreset.Reset, b.Center, b.Radius);
    }

    private void MenuFocusVertices_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedVertices.Count == 0) return;
        Vector3 sum = Vector3.Zero;
        foreach (int i in _vm.SelectedVertices) sum += _vm.Document.Vertices[i].Position;
        _renderer.Camera.Target = sum / _vm.SelectedVertices.Count;
    }

    private void MenuFocusBone_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedBone == null) return;
        _renderer.Camera.Target = _vm.SelectedBone.Model.Position;
    }

    private void ModeView_Click(object sender, RoutedEventArgs e) => _vm.ActiveWorkspace = WorkspaceMode.View;
    private void ModeEditMesh_Click(object sender, RoutedEventArgs e) => _vm.ActiveWorkspace = WorkspaceMode.EditMesh;
    private void ModeEditRig_Click(object sender, RoutedEventArgs e) => _vm.ActiveWorkspace = WorkspaceMode.EditRig;
    private void ModeWeight_Click(object sender, RoutedEventArgs e) => _vm.ActiveWorkspace = WorkspaceMode.WeightPaint;
    private void ModeTransform_Click(object sender, RoutedEventArgs e) => _vm.ActiveWorkspace = WorkspaceMode.TransformView;

    private void UpdateModeButtonHighlights()
    {
        var normal = (Style)FindResource(typeof(Button));
        var accent = (Style)FindResource("AccentButton");
        BtnModeView.Style = _vm.ActiveWorkspace == WorkspaceMode.View ? accent : normal;
        BtnModeEditMesh.Style = _vm.ActiveWorkspace == WorkspaceMode.EditMesh ? accent : normal;
        BtnModeEditRig.Style = _vm.ActiveWorkspace == WorkspaceMode.EditRig ? accent : normal;
        BtnModeWeight.Style = _vm.ActiveWorkspace == WorkspaceMode.WeightPaint ? accent : normal;
        BtnModeTransform.Style = _vm.ActiveWorkspace == WorkspaceMode.TransformView ? accent : normal;
    }

    private void RenderModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm == null || _suppressToolbarComboEvents || RenderModeCombo.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Tag?.ToString(), out int m)) _vm.ActiveRenderMode = (RenderMode)m;
    }

    private void SelectShapeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm == null || _suppressToolbarComboEvents || SelectShapeCombo.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Tag?.ToString(), out int s)) _vm.SelectionShape = (SelectionToolShape)s;
    }

    private void KeymapCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm == null || _suppressToolbarComboEvents || KeymapCombo.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Tag?.ToString(), out int k))
        {
            _vm.ActiveKeymap = (KeymapPreset)k;
            _vm.StatusMessage = _vm.KeymapHint;
        }
    }

    private void BrushModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm == null || _suppressToolbarComboEvents || BrushModeCombo.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Tag?.ToString(), out int m)) _vm.BrushMode = (WeightBrushMode)m;
    }

    private void GizmoTranslate_Click(object sender, RoutedEventArgs e) => _vm.ActiveGizmoMode = GizmoMode.Translate;
    private void GizmoRotate_Click(object sender, RoutedEventArgs e) => _vm.ActiveGizmoMode = GizmoMode.Rotate;
    private void GizmoScale_Click(object sender, RoutedEventArgs e) => _vm.ActiveGizmoMode = GizmoMode.Scale;

    private void MaterialListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _vm.MultiSelectedMaterialIndices.Clear();
        foreach (var item in MaterialListBox.SelectedItems)
            if (item is MaterialRowVm row) _vm.MultiSelectedMaterialIndices.Add(row.Index);
    }

    private void BoneTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is BoneRowVm bone) _vm.SelectedBone = bone;
    }

    private void ApplyModelInfo_Click(object sender, RoutedEventArgs e)
    {
        _vm.CommitModelInfoFields();
        _vm.StatusMessage = "已更新模型信息字段";
    }

    private void ResetMorphSliders_Click(object sender, RoutedEventArgs e)
    {
        foreach (var m in _vm.Morphs) m.PreviewWeight = 0f;
        _vm.Animation.Morphs.ResetAll();
    }

    private void VmdTimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_vm != null && !_vm.IsVmdPlaying && _vm.Animation.Vmd.Motion != null)
            _vm.ScrubVmdFrame((float)e.NewValue);
    }

    private void UndoHistoryList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (UndoHistoryList.SelectedItem is UndoHistoryEntry entry)
            _vm.Undo.JumpTo(entry.Index);
    }
}
