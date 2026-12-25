using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PmxStudio.Animation;
using PmxStudio.Animation.Skeleton;
using PmxStudio.App.Input;
using PmxStudio.Core.IO;
using PmxStudio.Core.Models;
using PmxStudio.Core.Services;
using PmxStudio.Core.Tools;
using PmxStudio.Core.Undo;
using PmxStudio.Rendering.D3D;
using PmxStudio.Rendering.Interaction;
using PmxStudio.Rendering.Picking;
using PmxStudio.Rendering.Textures;

namespace PmxStudio.App.ViewModels;

public enum WorkspaceMode
{
    View,
    EditMesh,
    EditRig,
    WeightPaint,
    TransformView
}

public enum SelectionToolShape
{
    Click,
    Box,
    Lasso
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    public D3D11DeviceManager DeviceManager { get; }
    public PmxGpuScene GpuScene { get; }
    public AnimationEngine Animation { get; } = new();
    public SpatialPicker Picker { get; } = new();
    public UndoManager Undo { get; } = new();
    public AutoSaveService AutoSave { get; }
    public TransformGizmo Gizmo { get; } = new();
    public WeightBrushEngine WeightBrush { get; } = new();

    public PmxDocument Document { get; private set; } = PmxDocument.CreateEmpty();
    public HashSet<int> SelectedVertices { get; } = [];
    public HashSet<int> PreviousSelectedVertices { get; private set; } = [];
    public Vector3? CopiedCenterVector { get; set; }

    [ObservableProperty] private string _windowTitle = "PmxStudio — 现代高性能 PMX 查看编辑器";
    [ObservableProperty] private string _statusMessage = "就绪 — 可直接拖入 .pmx 模型或 .vmd 动作文件";
    [ObservableProperty] private string _statsSummary = "";
    [ObservableProperty] private string _fpsText = "FPS: --";
    [ObservableProperty] private string _keymapHint = KeymapService.GetPresetSummary(KeymapPreset.PmxEditorClassic);
    [ObservableProperty] private WorkspaceMode _activeWorkspace = WorkspaceMode.View;
    [ObservableProperty] private KeymapPreset _activeKeymap = KeymapPreset.PmxEditorClassic;
    [ObservableProperty] private SelectionToolShape _selectionShape = SelectionToolShape.Box;
    [ObservableProperty] private RenderMode _activeRenderMode = RenderMode.MmdStandard;
    [ObservableProperty] private GizmoMode _activeGizmoMode = GizmoMode.Translate;

    // Viewport toggle states
    [ObservableProperty] private bool _showGrid = true;
    [ObservableProperty] private bool _showEdges = true;
    [ObservableProperty] private bool _showShadows = true;
    [ObservableProperty] private bool _wireframeOverlay;
    [ObservableProperty] private bool _showVertices;
    [ObservableProperty] private bool _showNormals;
    [ObservableProperty] private bool _frontVerticesOnly = true;
    [ObservableProperty] private bool _showBones;
    [ObservableProperty] private bool _showRigidBodies;
    [ObservableProperty] private bool _showJoints;
    [ObservableProperty] private bool _showGizmo = true;
    [ObservableProperty] private bool _isOrthographic;

    // Missing texture banner
    [ObservableProperty] private bool _hasMissingTextures;
    [ObservableProperty] private string _missingTextureBannerText = string.Empty;

    // Selection target filter (PE V/F/B/D/J)
    [ObservableProperty] private bool _selectVertexEnabled = true;
    [ObservableProperty] private bool _selectBoneEnabled = true;
    [ObservableProperty] private bool _selectRigidBodyEnabled;
    [ObservableProperty] private bool _selectJointEnabled;

    // Search filter
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _selectedLeftTabIndex = 2; // Default to Materials tab!
    [ObservableProperty] private int _selectedRightTabIndex = 0; // 0=属性, 1=权重, 2=体检, 3=历史

    // Model Info editable fields
    [ObservableProperty] private string _modelName = "";
    [ObservableProperty] private string _modelNameEnglish = "";
    [ObservableProperty] private string _modelComment = "";
    [ObservableProperty] private string _modelCommentEnglish = "";
    [ObservableProperty] private string _pmxFormatBadge = "PMX 2.0 · UTF-16LE";

    // Selected items across panels
    [ObservableProperty] private MaterialRowVm? _selectedMaterial;
    [ObservableProperty] private BoneRowVm? _selectedBone;
    [ObservableProperty] private MorphRowVm? _selectedMorph;
    [ObservableProperty] private RigidBodyRowVm? _selectedRigidBody;
    [ObservableProperty] private JointRowVm? _selectedJoint;
    [ObservableProperty] private DisplayFrameRowVm? _selectedDisplayFrame;
    [ObservableProperty] private SoftBodyRowVm? _selectedSoftBody;

    // Bone tree vs flat toggle
    [ObservableProperty] private bool _showBoneTreeView = true;

    // TransformView & VMD controls
    [ObservableProperty] private bool _enablePhysics = true;
    [ObservableProperty] private bool _enableIk = true;
    [ObservableProperty] private bool _isVmdPlaying;
    [ObservableProperty] private float _vmdCurrentFrame;
    [ObservableProperty] private int _vmdMaxFrame;
    [ObservableProperty] private string _vmdStatusText = "未加载 VMD 动作";

    // Weight brush UI bindings
    [ObservableProperty] private WeightBrushMode _brushMode = WeightBrushMode.Add;
    [ObservableProperty] private bool _brushW4Mode = true;
    [ObservableProperty] private float _brushRadius = 48f;
    [ObservableProperty] private float _brushStrength = 0.35f;
    [ObservableProperty] private float _brushTargetWeight = 1.0f;
    [ObservableProperty] private bool _brushMirrorX;

    // Collections
    public ObservableCollection<MaterialRowVm> Materials { get; } = [];
    public ObservableCollection<BoneRowVm> FlatBones { get; } = [];
    public ObservableCollection<BoneRowVm> RootBoneTree { get; } = [];
    public ObservableCollection<MorphRowVm> Morphs { get; } = [];
    public ObservableCollection<DisplayFrameRowVm> DisplayFrames { get; } = [];
    public ObservableCollection<RigidBodyRowVm> RigidBodies { get; } = [];
    public ObservableCollection<JointRowVm> Joints { get; } = [];
    public ObservableCollection<SoftBodyRowVm> SoftBodies { get; } = [];
    public ObservableCollection<DiagnosticRowVm> Diagnostics { get; } = [];
    public ObservableCollection<UndoHistoryEntry> UndoHistory { get; } = [];

    [ObservableProperty] private VirtualVertexList? _virtualVertices;
    [ObservableProperty] private int _diagnosticErrorCount;
    [ObservableProperty] private int _diagnosticWarningCount;
    [ObservableProperty] private int _undoDepth;
    [ObservableProperty] private int _redoDepth;

    public List<int> MultiSelectedMaterialIndices { get; } = [];

    public event Action? ModelReloaded;
    public event Action? ViewportOptionsChanged;

    public MainViewModel()
    {
        DeviceManager = new D3D11DeviceManager();
        GpuScene = new PmxGpuScene(DeviceManager);
        AutoSave = new AutoSaveService(interval: TimeSpan.FromMinutes(3));
        AutoSave.Attach(() => Document);
        AutoSave.BackupSaved += path =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
                StatusMessage = $"已自动防崩备份: {Path.GetFileName(path)}");

        DeviceManager.Textures.ThumbnailReady += OnThumbnailReady;
        Undo.HistoryChanged += OnUndoHistoryChanged;

        LoadDocumentInternal(PmxDocument.CreateEmpty("新建模型"), clearUndo: true);
    }

    public void OpenPmxFile(string path)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            var doc = PmxReader.ReadFile(path);
            sw.Stop();
            LoadDocumentInternal(doc, clearUndo: true);
            StatusMessage = $"已打开 {Path.GetFileName(path)} ({doc.Vertices.Length:N0} 顶点 / {doc.FaceCount:N0} 面 / {doc.Materials.Count} 材质，耗时 {sw.ElapsedMilliseconds} ms)";
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开模型失败: {ex.Message}";
            MessageBox.Show($"无法打开 PMX 文件:\n{ex.Message}", "PmxStudio 错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void SavePmxFile(string? path = null, bool? forcePmx21 = null)
    {
        string? target = path ?? Document.FilePath;
        if (string.IsNullOrEmpty(target)) return;
        try
        {
            CommitModelInfoFields();
            var sw = Stopwatch.StartNew();
            PmxWriter.WriteFileAtomic(Document, target, forcePmx21);
            sw.Stop();
            UpdateHeaderAndTitle();
            StatusMessage = $"已无损保存: {Path.GetFileName(target)} (PMX {Document.Header.Version:F1}，耗时 {sw.ElapsedMilliseconds} ms)";
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存失败: {ex.Message}";
            MessageBox.Show($"保存 PMX 文件失败:\n{ex.Message}", "PmxStudio 错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void OpenVmdFile(string path)
    {
        try
        {
            var motion = VmdReader.ReadFile(path);
            Animation.LoadVmd(motion);
            ActiveWorkspace = WorkspaceMode.TransformView;
            VmdMaxFrame = motion.MaxFrame;
            VmdCurrentFrame = 0f;
            IsVmdPlaying = true;
            Animation.Vmd.IsPlaying = true;
            VmdStatusText = $"{Path.GetFileName(path)} ({motion.MaxFrame} 帧 · 匹配骨骼 {Animation.Vmd.MatchedBoneTrackCount} / 表情 {Animation.Vmd.MatchedMorphTrackCount})";
            StatusMessage = $"已载入 VMD 动作: {VmdStatusText}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载 VMD 失败: {ex.Message}";
            MessageBox.Show($"无法读取 VMD 动作文件:\n{ex.Message}", "PmxStudio 错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadDocumentInternal(PmxDocument doc, bool clearUndo)
    {
        Document = doc;
        SelectedVertices.Clear();
        PreviousSelectedVertices.Clear();
        if (clearUndo) Undo.Clear();

        DeviceManager.Textures.ClearExternalCache();
        GpuScene.LoadDocument(doc, preloadTextures: true);
        Animation.Bind(doc);
        Animation.TransformModeActive = ActiveWorkspace == WorkspaceMode.TransformView;
        Animation.Physics.Enabled = EnablePhysics;
        Animation.EnableIk = EnableIk;
        _ = Picker.BuildAsync(doc);

        SyncAllViewCollections();
        RunDiagnostics();
        UpdateHeaderAndTitle();
        ModelReloaded?.Invoke();
    }

    public void RefreshAfterStructuralEdit(bool reloadTextures = false)
    {
        GpuScene.LoadDocument(Document, preloadTextures: reloadTextures);
        Animation.Bind(Document);
        Animation.TransformModeActive = ActiveWorkspace == WorkspaceMode.TransformView;
        Animation.Physics.Enabled = EnablePhysics;
        _ = Picker.BuildAsync(Document);
        SelectedVertices.RemoveWhere(v => (uint)v >= (uint)Document.Vertices.Length);
        SyncAllViewCollections();
        RunDiagnostics();
        UpdateHeaderAndTitle();
        UpdateGizmoPivot();
    }

    public void RefreshVerticesGpuOnly()
    {
        GpuScene.RefreshVertices();
        VirtualVertices = new VirtualVertexList(Document);
        UpdateGizmoPivot();
    }

    public void SyncAllViewCollections()
    {
        ModelName = Document.Info.Name;
        ModelNameEnglish = Document.Info.NameEnglish;
        ModelComment = Document.Info.Comment;
        ModelCommentEnglish = Document.Info.CommentEnglish;
        VirtualVertices = new VirtualVertexList(Document);

        RebuildFilteredCollections();
        RefreshUndoHistory();
        UpdateStatsSummary();
    }

    public void RebuildFilteredCollections()
    {
        string q = SearchQuery.Trim();
        bool hasQ = q.Length > 0;
        bool Match(string a, string b) => !hasQ ||
            a.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            b.Contains(q, StringComparison.OrdinalIgnoreCase);

        // Materials
        int prevMatIdx = SelectedMaterial?.Index ?? -1;
        Materials.Clear();
        for (int i = 0; i < Document.Materials.Count; i++)
        {
            var m = Document.Materials[i];
            if (!Match(m.Name, m.NameEnglish)) continue;
            BitmapSource? thumb = null;
            if ((uint)m.TextureIndex < (uint)GpuScene.ResolvedTexturePaths.Length)
                thumb = DeviceManager.Textures.TryGetThumbnail(GpuScene.ResolvedTexturePaths[m.TextureIndex]);
            var row = new MaterialRowVm(i, m, Document.Textures, thumb);
            row.VisibilityToggleRequested += ToggleMaterialVisibilityWithUndo;
            Materials.Add(row);
        }
        SelectedMaterial = Materials.FirstOrDefault(m => m.Index == prevMatIdx) ?? Materials.FirstOrDefault();

        // Bones (flat + tree)
        int prevBoneIdx = SelectedBone?.Index ?? -1;
        FlatBones.Clear();
        RootBoneTree.Clear();
        var allNodes = new BoneRowVm[Document.Bones.Count];
        for (int i = 0; i < Document.Bones.Count; i++)
        {
            allNodes[i] = new BoneRowVm(i, Document.Bones[i]);
            if (Match(Document.Bones[i].Name, Document.Bones[i].NameEnglish))
                FlatBones.Add(allNodes[i]);
        }
        for (int i = 0; i < allNodes.Length; i++)
        {
            int parent = Document.Bones[i].ParentBoneIndex;
            if ((uint)parent < (uint)allNodes.Length && parent != i)
                allNodes[parent].Children.Add(allNodes[i]);
            else
                RootBoneTree.Add(allNodes[i]);
        }
        SelectedBone = FlatBones.FirstOrDefault(b => b.Index == prevBoneIdx) ?? FlatBones.FirstOrDefault();

        // Morphs
        int prevMorphIdx = SelectedMorph?.Index ?? -1;
        Morphs.Clear();
        for (int i = 0; i < Document.Morphs.Count; i++)
        {
            var mo = Document.Morphs[i];
            if (!Match(mo.Name, mo.NameEnglish)) continue;
            var vm = new MorphRowVm(i, mo, Animation.Morphs.GetWeight(i));
            vm.PreviewWeightChanged += OnMorphSliderChanged;
            Morphs.Add(vm);
        }
        SelectedMorph = Morphs.FirstOrDefault(m => m.Index == prevMorphIdx) ?? Morphs.FirstOrDefault();

        // Display Frames
        DisplayFrames.Clear();
        for (int i = 0; i < Document.DisplayFrames.Count; i++)
        {
            var df = Document.DisplayFrames[i];
            if (Match(df.Name, df.NameEnglish))
                DisplayFrames.Add(new DisplayFrameRowVm(i, df));
        }
        SelectedDisplayFrame = DisplayFrames.FirstOrDefault();

        // Rigid Bodies
        int prevRbIdx = SelectedRigidBody?.Index ?? -1;
        RigidBodies.Clear();
        for (int i = 0; i < Document.RigidBodies.Count; i++)
        {
            var rb = Document.RigidBodies[i];
            if (Match(rb.Name, rb.NameEnglish))
                RigidBodies.Add(new RigidBodyRowVm(i, rb));
        }
        SelectedRigidBody = RigidBodies.FirstOrDefault(r => r.Index == prevRbIdx) ?? RigidBodies.FirstOrDefault();

        // Joints
        int prevJIdx = SelectedJoint?.Index ?? -1;
        Joints.Clear();
        for (int i = 0; i < Document.Joints.Count; i++)
        {
            var j = Document.Joints[i];
            if (Match(j.Name, j.NameEnglish))
                Joints.Add(new JointRowVm(i, j, Document.RigidBodies.Count));
        }
        SelectedJoint = Joints.FirstOrDefault(j => j.Index == prevJIdx) ?? Joints.FirstOrDefault();

        // SoftBodies
        SoftBodies.Clear();
        for (int i = 0; i < Document.SoftBodies.Count; i++)
        {
            var sb = Document.SoftBodies[i];
            if (Match(sb.Name, sb.NameEnglish))
                SoftBodies.Add(new SoftBodyRowVm(i, sb));
        }
        SelectedSoftBody = SoftBodies.FirstOrDefault();
    }

    public void CommitModelInfoFields()
    {
        if (Document.Info.Name == ModelName && Document.Info.NameEnglish == ModelNameEnglish &&
            Document.Info.Comment == ModelComment && Document.Info.CommentEnglish == ModelCommentEnglish)
            return;

        var before = Document.Info.Clone();
        var after = new PmxModelInfo
        {
            Name = ModelName,
            NameEnglish = ModelNameEnglish,
            Comment = ModelComment,
            CommentEnglish = ModelCommentEnglish
        };

        Undo.ExecuteAndPush(new DelegateUndoCommand(
            "修改模型信息",
            execute: () => ApplyModelInfoSnapshot(after),
            undo: () => ApplyModelInfoSnapshot(before)));
    }

    private void ApplyModelInfoSnapshot(PmxModelInfo info)
    {
        Document.Info = info.Clone();
        Document.IsDirty = true;
        ModelName = info.Name;
        ModelNameEnglish = info.NameEnglish;
        ModelComment = info.Comment;
        ModelCommentEnglish = info.CommentEnglish;
        UpdateHeaderAndTitle();
    }

    public void SaveSelectionSnapshotForCtrlQ()
    {
        PreviousSelectedVertices = new HashSet<int>(SelectedVertices);
    }

    public void RestorePreviousSelection()
    {
        var temp = new HashSet<int>(SelectedVertices);
        SelectedVertices.Clear();
        foreach (int v in PreviousSelectedVertices)
            if ((uint)v < (uint)Document.Vertices.Length)
                SelectedVertices.Add(v);
        PreviousSelectedVertices = temp;
        UpdateGizmoPivot();
        StatusMessage = $"已恢复上一次选区（共 {SelectedVertices.Count:N0} 个顶点）";
    }

    public void UpdateGizmoPivot()
    {
        if (ActiveWorkspace == WorkspaceMode.TransformView && SelectedBone != null)
        {
            int bi = SelectedBone.Index;
            if ((uint)bi < (uint)Animation.BoneWorldMatrices.Length)
            {
                Gizmo.Pivot = Animation.BoneWorldMatrices[bi].Translation;
                Gizmo.Orientation = MmdMath.SafeNormalize(Quaternion.CreateFromRotationMatrix(Animation.BoneWorldMatrices[bi]));
                Gizmo.Visible = ShowGizmo;
                return;
            }
        }

        if (SelectedVertices.Count > 0)
        {
            Vector3 sum = Vector3.Zero;
            int cnt = 0;
            foreach (int vi in SelectedVertices)
            {
                if ((uint)vi < (uint)Document.Vertices.Length)
                {
                    sum += Document.Vertices[vi].Position;
                    cnt++;
                }
            }
            if (cnt > 0)
            {
                Gizmo.Pivot = sum / cnt;
                Gizmo.Orientation = Quaternion.Identity;
                Gizmo.Visible = ShowGizmo;
                return;
            }
        }

        if (ActiveWorkspace == WorkspaceMode.EditRig)
        {
            if (SelectedRigidBody != null && ShowRigidBodies)
            {
                Gizmo.Pivot = SelectedRigidBody.Model.Position;
                Gizmo.Orientation = MmdMath.CreateQuaternionFromEulerZxy(SelectedRigidBody.Model.Rotation);
                Gizmo.Visible = ShowGizmo;
                return;
            }
            if (SelectedJoint != null && ShowJoints)
            {
                Gizmo.Pivot = SelectedJoint.Model.Position;
                Gizmo.Orientation = MmdMath.CreateQuaternionFromEulerZxy(SelectedJoint.Model.Rotation);
                Gizmo.Visible = ShowGizmo;
                return;
            }
            if (SelectedBone != null)
            {
                Gizmo.Pivot = SelectedBone.Model.Position;
                Gizmo.Orientation = Quaternion.Identity;
                Gizmo.Visible = ShowGizmo;
                return;
            }
        }

        Gizmo.Visible = false;
    }

    public void ExecuteStructuralEdit(string description, Action<PmxDocument> mutation, bool reloadTextures = false)
    {
        var before = Document.DeepClone();
        mutation(Document);
        var after = Document.DeepClone();
        // PushAlreadyExecuted raises HistoryChanged(true) -> OnUndoHistoryChanged(true) -> RefreshAfterStructuralEdit(false).
        Undo.PushAlreadyExecuted(new DocumentSnapshotCommand(Document, description, before, after));
        if (reloadTextures)
        {
            GpuScene.RefreshTexturePaths();
            SyncAllViewCollections();
        }
    }

    // === Power Modeling & Diagnostic Commands ===

    [RelayCommand]
    public void RunDiagnostics()
    {
        var results = ModelDiagnostics.Analyze(Document);
        Diagnostics.Clear();
        int errs = 0, warns = 0;
        foreach (var item in results)
        {
            Diagnostics.Add(new DiagnosticRowVm(item));
            if (item.Severity == DiagnosticSeverity.Error) errs++;
            else if (item.Severity == DiagnosticSeverity.Warning) warns++;
        }
        DiagnosticErrorCount = errs;
        DiagnosticWarningCount = warns;

        int missingTex = results.Count(r => r.Code == "TEX_MISSING");
        if (missingTex > 0)
        {
            HasMissingTextures = true;
            MissingTextureBannerText = $"⚠ 检测到 {missingTex} 张贴图缺失（模型目录缺少贴图文件夹），已采用柔和浅灰底展示，可一键重定位贴图目录或切换纯白模视图";
        }
        else
        {
            HasMissingTextures = false;
            MissingTextureBannerText = string.Empty;
        }
    }

    [RelayCommand]
    public void DismissMissingTextureBanner() => HasMissingTextures = false;

    [RelayCommand]
    public void SwitchToFlatClay() => ActiveRenderMode = RenderMode.FlatClay;

    public void ToggleMaterialVisibilityWithUndo(int materialIndex, bool newVisible)
    {
        if ((uint)materialIndex >= (uint)Document.Materials.Count) return;
        bool oldVisible = Document.Materials[materialIndex].IsVisible;
        if (oldVisible == newVisible) return;

        string matName = Document.Materials[materialIndex].Name;
        Undo.ExecuteAndPush(new DelegateUndoCommand(
            $"{(newVisible ? "显示" : "隐藏")}材质 [{matName}]",
            execute: () => SetSingleMaterialVisibility(materialIndex, newVisible),
            undo: () => SetSingleMaterialVisibility(materialIndex, oldVisible)));
    }

    private void SetSingleMaterialVisibility(int materialIndex, bool visible)
    {
        if ((uint)materialIndex >= (uint)Document.Materials.Count) return;
        Document.Materials[materialIndex].IsVisible = visible;
        var row = Materials.FirstOrDefault(m => m.Index == materialIndex);
        row?.SetVisibleSilently(visible);
        ViewportOptionsChanged?.Invoke();
    }

    private void ApplyVisibilityMask(bool[] mask)
    {
        int n = Math.Min(Document.Materials.Count, mask.Length);
        for (int i = 0; i < n; i++)
            Document.Materials[i].IsVisible = mask[i];
        foreach (var row in Materials)
            if ((uint)row.Index < (uint)mask.Length)
                row.SetVisibleSilently(mask[row.Index]);
        ViewportOptionsChanged?.Invoke();
    }

    public bool CommitMaterialEdit(int materialIndex, PmxMaterial newState, string actionName = "修改材质属性")
    {
        if ((uint)materialIndex >= (uint)Document.Materials.Count) return false;
        var before = Document.Materials[materialIndex].Clone();
        var after = newState.Clone();
        after.IsVisible = before.IsVisible;
        if (MaterialEquals(before, after)) return false;

        Undo.ExecuteAndPush(new DelegateUndoCommand(
            $"{actionName} [{after.Name}]",
            execute: () => ApplyMaterialSnapshot(materialIndex, after),
            undo: () => ApplyMaterialSnapshot(materialIndex, before)));
        return true;
    }

    private void ApplyMaterialSnapshot(int index, PmxMaterial snap)
    {
        if ((uint)index >= (uint)Document.Materials.Count) return;
        bool vis = Document.Materials[index].IsVisible;
        var copy = snap.Clone();
        copy.IsVisible = vis;
        Document.Materials[index] = copy;
        Document.IsDirty = true;
        var row = Materials.FirstOrDefault(m => m.Index == index);
        row?.SyncFromModel(copy);
        if (Animation.Morphs.MorphCount >= 0)
        {
            Animation.Morphs.IsDirty = true;
            Animation.Morphs.Evaluate();
        }
        ViewportOptionsChanged?.Invoke();
    }

    public bool CommitBoneEdit(int boneIndex, PmxBone newState, string actionName = "修改骨骼属性")
    {
        if ((uint)boneIndex >= (uint)Document.Bones.Count) return false;
        var before = Document.Bones[boneIndex].Clone();
        var after = newState.Clone();
        if (BoneEquals(before, after)) return false;

        Undo.ExecuteAndPush(new DelegateUndoCommand(
            $"{actionName} [{after.Name}]",
            execute: () => ApplyBoneSnapshot(boneIndex, after),
            undo: () => ApplyBoneSnapshot(boneIndex, before),
            requiresFullRebuild: true));
        return true;
    }

    private void ApplyBoneSnapshot(int index, PmxBone snap)
    {
        if ((uint)index >= (uint)Document.Bones.Count) return;
        Document.Bones[index] = snap.Clone();
        Document.IsDirty = true;
    }

    public bool CommitRigidBodyEdit(int rbIndex, PmxRigidBody newState, string actionName = "修改刚体属性")
    {
        if ((uint)rbIndex >= (uint)Document.RigidBodies.Count) return false;
        var before = Document.RigidBodies[rbIndex].Clone();
        var after = newState.Clone();
        if (RigidBodyEquals(before, after)) return false;

        Undo.ExecuteAndPush(new DelegateUndoCommand(
            $"{actionName} [{after.Name}]",
            execute: () => ApplyRigidBodySnapshot(rbIndex, after),
            undo: () => ApplyRigidBodySnapshot(rbIndex, before)));
        return true;
    }

    private void ApplyRigidBodySnapshot(int index, PmxRigidBody snap)
    {
        if ((uint)index >= (uint)Document.RigidBodies.Count) return;
        Document.RigidBodies[index] = snap.Clone();
        Document.IsDirty = true;
        RebuildRigidBodyRow(index);
        UpdateGizmoPivot();
        ViewportOptionsChanged?.Invoke();
    }

    private void RebuildRigidBodyRow(int index)
    {
        for (int i = 0; i < RigidBodies.Count; i++)
        {
            if (RigidBodies[i].Index == index)
            {
                bool wasSel = SelectedRigidBody?.Index == index;
                RigidBodies[i] = new RigidBodyRowVm(index, Document.RigidBodies[index]);
                if (wasSel) SelectedRigidBody = RigidBodies[i];
                break;
            }
        }
    }

    public bool CommitJointEdit(int jointIndex, PmxJoint newState, string actionName = "修改 Joint 属性")
    {
        if ((uint)jointIndex >= (uint)Document.Joints.Count) return false;
        var before = Document.Joints[jointIndex].Clone();
        var after = newState.Clone();
        if (JointEquals(before, after)) return false;

        Undo.ExecuteAndPush(new DelegateUndoCommand(
            $"{actionName} [{after.Name}]",
            execute: () => ApplyJointSnapshot(jointIndex, after),
            undo: () => ApplyJointSnapshot(jointIndex, before)));
        return true;
    }

    private void ApplyJointSnapshot(int index, PmxJoint snap)
    {
        if ((uint)index >= (uint)Document.Joints.Count) return;
        Document.Joints[index] = snap.Clone();
        Document.IsDirty = true;
        for (int i = 0; i < Joints.Count; i++)
        {
            if (Joints[i].Index == index)
            {
                bool wasSel = SelectedJoint?.Index == index;
                Joints[i] = new JointRowVm(index, Document.Joints[index], Document.RigidBodies.Count);
                if (wasSel) SelectedJoint = Joints[i];
                break;
            }
        }
        UpdateGizmoPivot();
        ViewportOptionsChanged?.Invoke();
    }

    public void CommitTransformPoseEdit(int boneIndex, Vector3 beforeTrans, Quaternion beforeRot, Vector3 afterTrans, Quaternion afterRot)
    {
        if ((uint)boneIndex >= (uint)Document.Bones.Count) return;
        if (Vector3.DistanceSquared(beforeTrans, afterTrans) < 1e-8f &&
            MathF.Abs(Quaternion.Dot(beforeRot, afterRot)) > 0.999999f)
            return;

        string boneName = Document.Bones[boneIndex].Name;
        Undo.PushAlreadyExecuted(new DelegateUndoCommand(
            $"摆 Pose [{boneName}]",
            execute: () =>
            {
                Animation.SetUserBoneTransform(boneIndex, afterTrans, afterRot);
                Animation.Update(0f);
                UpdateGizmoPivot();
            },
            undo: () =>
            {
                Animation.SetUserBoneTransform(boneIndex, beforeTrans, beforeRot);
                Animation.Update(0f);
                UpdateGizmoPivot();
            }));
    }

    private static bool MaterialEquals(PmxMaterial a, PmxMaterial b) =>
        a.Name == b.Name &&
        a.NameEnglish == b.NameEnglish &&
        Vector4.DistanceSquared(a.Diffuse, b.Diffuse) < 1e-8f &&
        Vector3.DistanceSquared(a.Specular, b.Specular) < 1e-8f &&
        MathF.Abs(a.SpecularPower - b.SpecularPower) < 1e-5f &&
        Vector3.DistanceSquared(a.Ambient, b.Ambient) < 1e-8f &&
        a.DrawFlags == b.DrawFlags &&
        Vector4.DistanceSquared(a.EdgeColor, b.EdgeColor) < 1e-8f &&
        MathF.Abs(a.EdgeSize - b.EdgeSize) < 1e-5f &&
        a.TextureIndex == b.TextureIndex &&
        a.SphereTextureIndex == b.SphereTextureIndex &&
        a.SphereMode == b.SphereMode &&
        a.SharedToonFlag == b.SharedToonFlag &&
        a.ToonIndex == b.ToonIndex &&
        a.Memo == b.Memo;

    private static bool BoneEquals(PmxBone a, PmxBone b) =>
        a.Name == b.Name &&
        a.NameEnglish == b.NameEnglish &&
        Vector3.DistanceSquared(a.Position, b.Position) < 1e-8f &&
        a.ParentBoneIndex == b.ParentBoneIndex &&
        a.DeformHierarchy == b.DeformHierarchy &&
        a.Flags == b.Flags;

    private static bool RigidBodyEquals(PmxRigidBody a, PmxRigidBody b) =>
        a.Name == b.Name &&
        a.BoneIndex == b.BoneIndex &&
        a.Group == b.Group &&
        a.CollisionMask == b.CollisionMask &&
        a.Shape == b.Shape &&
        Vector3.DistanceSquared(a.Size, b.Size) < 1e-8f &&
        Vector3.DistanceSquared(a.Position, b.Position) < 1e-8f &&
        Vector3.DistanceSquared(a.Rotation, b.Rotation) < 1e-8f &&
        MathF.Abs(a.Mass - b.Mass) < 1e-5f &&
        MathF.Abs(a.LinearDamping - b.LinearDamping) < 1e-5f &&
        MathF.Abs(a.AngularDamping - b.AngularDamping) < 1e-5f &&
        a.PhysicsMode == b.PhysicsMode;

    private static bool JointEquals(PmxJoint a, PmxJoint b) =>
        a.Name == b.Name &&
        a.Type == b.Type &&
        a.RigidBodyA == b.RigidBodyA &&
        a.RigidBodyB == b.RigidBodyB &&
        Vector3.DistanceSquared(a.Position, b.Position) < 1e-8f &&
        Vector3.DistanceSquared(a.Rotation, b.Rotation) < 1e-8f;

    [RelayCommand]
    public void AutoFixDiagnostics()
    {
        int fixedCount = 0;
        ExecuteStructuralEdit("一键体检自动修复", doc => fixedCount = ModelDiagnostics.AutoFixAll(doc), reloadTextures: true);
        StatusMessage = fixedCount > 0 ? $"体检自动修复完成（已修复 {fixedCount} 项问题）" : "模型状态健康，无需自动修复";
    }

    [RelayCommand]
    public void DeleteSelectedMaterialsAndOrphans()
    {
        var targets = MultiSelectedMaterialIndices.Count > 0
            ? MultiSelectedMaterialIndices.ToList()
            : (SelectedMaterial != null ? [SelectedMaterial.Index] : new List<int>());
        if (targets.Count == 0)
        {
            StatusMessage = "请先在材质列表中选中要删除的材质";
            return;
        }
        int beforeV = Document.Vertices.Length;
        int removed = 0;
        ExecuteStructuralEdit($"一键删件（删除 {targets.Count} 个材质及孤立顶点）",
            doc => removed = ModelingOperations.DeleteMaterialsAndOrphans(doc, targets));
        int cleanedV = beforeV - Document.Vertices.Length;
        StatusMessage = $"已删除 {removed} 个材质并自动清理 {cleanedV:N0} 个孤立顶点（可 Ctrl+Z 撤销）";
    }

    [RelayCommand]
    public void SplitSelectedToNewMaterial()
    {
        if (SelectedVertices.Count < 3)
        {
            StatusMessage = "请先在 3D 视口中框选/套索选中要分离的顶点";
            return;
        }
        int newIdx = -1;
        ExecuteStructuralEdit("分离选中区域为新材质",
            doc => newIdx = ModelingOperations.SplitSelectedToNewMaterial(doc, SelectedVertices, $"分离材质_{doc.Materials.Count}"));
        StatusMessage = newIdx >= 0 ? $"已成功分离为新材质 #{newIdx}" : "选中顶点未构成完整三角面";
    }

    [RelayCommand]
    public void DeleteSelectedVertices()
    {
        if (SelectedVertices.Count == 0) return;
        int removed = 0;
        var copy = SelectedVertices.ToList();
        ExecuteStructuralEdit($"删除 {copy.Count} 个顶点", doc => removed = ModelingOperations.DeleteVertices(doc, copy));
        StatusMessage = $"已删除 {removed:N0} 个顶点并安全重排索引";
    }

    [RelayCommand]
    public void ExpandSelectionConnected()
    {
        if (SelectedVertices.Count == 0) return;
        SaveSelectionSnapshotForCtrlQ();
        var expanded = ModelingOperations.ExpandSelectionToConnectedVertices(Document, SelectedVertices);
        SelectedVertices.Clear();
        foreach (int v in expanded) SelectedVertices.Add(v);
        UpdateGizmoPivot();
        StatusMessage = $"已扩展选中所有相邻拓扑顶点（共 {SelectedVertices.Count:N0} 点）";
    }

    [RelayCommand]
    public void AverageSelectedNormals()
    {
        if (SelectedVertices.Count == 0) return;
        var indices = SelectedVertices.ToArray();
        var before = indices.Select(i => Document.Vertices[i]).ToArray();
        ModelingOperations.AverageSelectedNormals(Document, indices);
        var after = indices.Select(i => Document.Vertices[i]).ToArray();
        Undo.PushAlreadyExecuted(new VertexDeltaCommand(Document, $"平均化 {indices.Length} 个顶点法线", indices, before, after));
        RefreshVerticesGpuOnly();
        StatusMessage = $"已平均化 {indices.Length:N0} 个选中顶点法线";
    }

    [RelayCommand]
    public void CreateBoneAtSelectionCenter()
    {
        if (SelectedVertices.Count == 0)
        {
            StatusMessage = "请先在视口选中顶点";
            return;
        }
        int newBone = -1;
        ExecuteStructuralEdit("在选区中心新建骨骼并赋权",
            doc => newBone = ModelingOperations.CreateBoneAtSelectionCenter(doc, SelectedVertices, $"新建骨骼_{doc.Bones.Count}"));
        StatusMessage = $"已在选区中心新建骨骼 #{newBone} 并赋予权重";
    }

    [RelayCommand]
    public void AutoWeightByBoneAxis()
    {
        if (SelectedVertices.Count == 0) return;
        var indices = SelectedVertices.ToArray();
        var before = indices.Select(i => Document.Vertices[i]).ToArray();
        ModelingOperations.AutoWeightByBoneAxis(Document, indices);
        var after = indices.Select(i => Document.Vertices[i]).ToArray();
        Undo.PushAlreadyExecuted(new VertexDeltaCommand(Document, $"按骨骼轴自动赋权 ({indices.Length}点)", indices, before, after));
        RefreshVerticesGpuOnly();
        StatusMessage = $"已按最近骨骼轴重新计算 {indices.Length:N0} 个顶点权重";
    }

    [RelayCommand]
    public void MirrorSelectedBoneX()
    {
        if (SelectedBone == null) return;
        int idx = SelectedBone.Index;
        List<int> created = [];
        ExecuteStructuralEdit($"X 轴镜像骨骼 [{Document.Bones[idx].Name}]",
            doc => created = ModelingOperations.MirrorBonesX(doc, [idx]));
        StatusMessage = $"已镜像创建 {created.Count} 根对称骨骼";
    }

    [RelayCommand]
    public void MirrorSelectedRigidBodyX()
    {
        if (SelectedRigidBody == null) return;
        int idx = SelectedRigidBody.Index;
        List<int> created = [];
        ExecuteStructuralEdit($"X 轴镜像刚体与关联 Joint [{Document.RigidBodies[idx].Name}]",
            doc => created = ModelingOperations.MirrorRigidBodiesAndJointsX(doc, [idx]));
        StatusMessage = $"已镜像创建 {created.Count} 个刚体及其关联 Joint";
    }

    [RelayCommand]
    public void MoveSelectedBoneUp()
    {
        if (SelectedBone == null || SelectedBone.Index <= 0) return;
        int idx = SelectedBone.Index;
        ExecuteStructuralEdit($"骨骼上移 [{Document.Bones[idx].Name}]", doc => ModelingOperations.MoveBone(doc, idx, idx - 1));
        SelectedBone = FlatBones.FirstOrDefault(b => b.Index == idx - 1);
    }

    [RelayCommand]
    public void MoveSelectedBoneDown()
    {
        if (SelectedBone == null || SelectedBone.Index >= Document.Bones.Count - 1) return;
        int idx = SelectedBone.Index;
        ExecuteStructuralEdit($"骨骼下移 [{Document.Bones[idx].Name}]", doc => ModelingOperations.MoveBone(doc, idx, idx + 1));
        SelectedBone = FlatBones.FirstOrDefault(b => b.Index == idx + 1);
    }

    [RelayCommand]
    public void BatchSetMaterialsFlags(string flagAction)
    {
        var targets = MultiSelectedMaterialIndices.Count > 0
            ? MultiSelectedMaterialIndices.ToList()
            : (SelectedMaterial != null ? [SelectedMaterial.Index] : new List<int>());
        if (targets.Count == 0) return;

        ExecuteStructuralEdit($"批量修改 {targets.Count} 个材质属性 ({flagAction})", doc =>
        {
            foreach (int i in targets)
            {
                if ((uint)i >= (uint)doc.Materials.Count) continue;
                var m = doc.Materials[i];
                switch (flagAction)
                {
                    case "DoubleSidedOn": m.DrawFlags |= PmxMaterialDrawFlags.DoubleSided; break;
                    case "DoubleSidedOff": m.DrawFlags &= ~PmxMaterialDrawFlags.DoubleSided; break;
                    case "EdgeOn": m.DrawFlags |= PmxMaterialDrawFlags.DrawEdge; break;
                    case "EdgeOff": m.DrawFlags &= ~PmxMaterialDrawFlags.DrawEdge; break;
                    case "ShadowOn": m.DrawFlags |= PmxMaterialDrawFlags.GroundShadow | PmxMaterialDrawFlags.SelfShadowMap | PmxMaterialDrawFlags.SelfShadow; break;
                    case "ShadowOff": m.DrawFlags &= ~(PmxMaterialDrawFlags.GroundShadow | PmxMaterialDrawFlags.SelfShadowMap | PmxMaterialDrawFlags.SelfShadow); break;
                }
            }
        });
        StatusMessage = $"已批量更新 {targets.Count} 个材质渲染属性";
    }

    [RelayCommand]
    public void ShowAllMaterials()
    {
        if (Document.Materials.Count == 0) return;
        bool[] before = Document.Materials.Select(m => m.IsVisible).ToArray();
        if (before.All(v => v)) return;
        bool[] after = Enumerable.Repeat(true, before.Length).ToArray();
        Undo.ExecuteAndPush(new DelegateUndoCommand(
            "显示全部材质",
            execute: () => ApplyVisibilityMask(after),
            undo: () => ApplyVisibilityMask(before)));
    }

    [RelayCommand]
    public void IsolateSelectedMaterials()
    {
        var targets = MultiSelectedMaterialIndices.Count > 0
            ? new HashSet<int>(MultiSelectedMaterialIndices)
            : (SelectedMaterial != null ? new HashSet<int> { SelectedMaterial.Index } : []);
        if (targets.Count == 0 || Document.Materials.Count == 0) return;

        bool[] before = Document.Materials.Select(m => m.IsVisible).ToArray();
        bool[] after = Enumerable.Range(0, Document.Materials.Count).Select(i => targets.Contains(i)).ToArray();
        if (before.SequenceEqual(after)) return;

        Undo.ExecuteAndPush(new DelegateUndoCommand(
            $"仅显示选中材质 ({targets.Count}个)",
            execute: () => ApplyVisibilityMask(after),
            undo: () => ApplyVisibilityMask(before)));
    }

    [RelayCommand]
    public void BakeCurrentPoseToMesh()
    {
        if (Document.Vertices.Length == 0) return;
        Animation.Update(0f);
        var baked = Animation.BakeCurrentPoseVertices();
        ExecuteStructuralEdit("将当前 TransformView 姿态烘焙至基础网格", doc => doc.Vertices = baked);
        Animation.ResetAll();
        foreach (var m in Morphs) m.PreviewWeight = 0f;
        StatusMessage = "已将当前变形姿态烘焙为新基础网格（如 A-Pose → T-Pose，可随时另存为或撤销）";
    }

    [RelayCommand]
    public void ResetTransformPose()
    {
        Animation.ResetAll();
        foreach (var m in Morphs) m.PreviewWeight = 0f;
        VmdCurrentFrame = 0f;
        IsVmdPlaying = false;
        StatusMessage = "已重置全部骨骼姿态、表情滑条与物理刚体";
    }

    [RelayCommand]
    public void ToggleVmdPlay()
    {
        if (Animation.Vmd.Motion == null)
        {
            StatusMessage = "请先点击「载入 VMD」或直接拖入 .vmd 动作文件";
            return;
        }
        IsVmdPlaying = !IsVmdPlaying;
        Animation.Vmd.IsPlaying = IsVmdPlaying;
    }

    [RelayCommand]
    public void StepVmdFrame(string deltaStr)
    {
        if (!int.TryParse(deltaStr, out int delta)) return;
        Animation.Vmd.IsPlaying = false;
        IsVmdPlaying = false;
        Animation.Vmd.StepFrame(delta);
        VmdCurrentFrame = Animation.Vmd.CurrentFrame;
        Animation.Update(1f / 60f);
    }

    [RelayCommand(CanExecute = nameof(CanPerformUndo))]
    public void PerformUndo()
    {
        string? desc = Undo.PeekUndoDescription();
        if (Undo.Undo())
            StatusMessage = $"已撤销: {desc}（剩余可撤销 {Undo.UndoCount} 步）";
        else
            StatusMessage = "没有可撤销的操作";
    }

    private bool CanPerformUndo() => Undo.CanUndo;

    [RelayCommand(CanExecute = nameof(CanPerformRedo))]
    public void PerformRedo()
    {
        string? desc = Undo.PeekRedoDescription();
        if (Undo.Redo())
            StatusMessage = $"已重做: {desc}（剩余可重做 {Undo.RedoCount} 步）";
        else
            StatusMessage = "没有可重做的操作";
    }

    private bool CanPerformRedo() => Undo.CanRedo;

    public void SyncRendererOptions(ViewportRenderer renderer)
    {
        var o = renderer.Options;
        o.Mode = ActiveRenderMode;
        o.ShowGrid = ShowGrid;
        o.ShowEdges = ShowEdges;
        o.ShowShadows = ShowShadows;
        o.WireframeOverlay = WireframeOverlay;
        o.ShowVertices = ShowVertices || ActiveWorkspace == WorkspaceMode.EditMesh;
        o.ShowNormals = ShowNormals;
        o.ShowBones = ShowBones || ActiveWorkspace is WorkspaceMode.EditRig or WorkspaceMode.WeightPaint or WorkspaceMode.TransformView;
        o.ShowRigidBodies = ShowRigidBodies;
        o.ShowJoints = ShowJoints;
        o.ShowGizmo = ShowGizmo;
        o.SelectedBoneIndex = SelectedBone?.Index ?? -1;
        o.SelectedRigidBodyIndex = SelectedRigidBody?.Index ?? -1;
        o.SelectedJointIndex = SelectedJoint?.Index ?? -1;
        renderer.Camera.IsOrthographic = IsOrthographic;
    }

    public void TickAnimation(float dt)
    {
        Animation.TransformModeActive = ActiveWorkspace == WorkspaceMode.TransformView;
        Animation.Physics.Enabled = EnablePhysics;
        Animation.EnableIk = EnableIk;
        Animation.Update(dt);

        if (Animation.Vmd.Motion != null && Animation.Vmd.IsPlaying)
        {
            VmdCurrentFrame = Animation.Vmd.CurrentFrame;
        }
    }

    partial void OnSearchQueryChanged(string value) => RebuildFilteredCollections();

    partial void OnActiveWorkspaceChanged(WorkspaceMode value)
    {
        Animation.TransformModeActive = value == WorkspaceMode.TransformView;
        if (value == WorkspaceMode.WeightPaint)
        {
            ActiveRenderMode = RenderMode.WeightHeatmap;
            SelectedRightTabIndex = 1;
            if (SelectedBone != null) WeightBrush.ActiveBoneIndex = SelectedBone.Index;
        }
        else if (ActiveRenderMode == RenderMode.WeightHeatmap && value != WorkspaceMode.WeightPaint)
        {
            ActiveRenderMode = RenderMode.MmdStandard;
        }
        if (value == WorkspaceMode.TransformView)
        {
            AutoSelectBoneGizmoMode(SelectedBone?.Model);
        }
        UpdateGizmoPivot();
        ViewportOptionsChanged?.Invoke();
    }

    private void AutoSelectBoneGizmoMode(PmxBone? bone)
    {
        if (bone == null) return;
        bool movable = (bone.Flags & PmxBoneFlags.Movable) != 0;
        ActiveGizmoMode = movable ? GizmoMode.Translate : GizmoMode.Rotate;
    }

    partial void OnActiveKeymapChanged(KeymapPreset value) => KeymapHint = KeymapService.GetPresetSummary(value);
    partial void OnActiveRenderModeChanged(RenderMode value) => ViewportOptionsChanged?.Invoke();
    partial void OnActiveGizmoModeChanged(GizmoMode value) { Gizmo.Mode = value; ViewportOptionsChanged?.Invoke(); }
    partial void OnShowGridChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnShowEdgesChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnShowShadowsChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnWireframeOverlayChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnShowVerticesChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnShowNormalsChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnShowBonesChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnShowRigidBodiesChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnShowJointsChanged(bool value) => ViewportOptionsChanged?.Invoke();
    partial void OnShowGizmoChanged(bool value) { UpdateGizmoPivot(); ViewportOptionsChanged?.Invoke(); }
    partial void OnIsOrthographicChanged(bool value) => ViewportOptionsChanged?.Invoke();

    partial void OnSelectedBoneChanged(BoneRowVm? value)
    {
        if (value != null)
        {
            WeightBrush.ActiveBoneIndex = value.Index;
            if (ActiveWorkspace == WorkspaceMode.TransformView)
                AutoSelectBoneGizmoMode(value.Model);
        }
        UpdateGizmoPivot();
        ViewportOptionsChanged?.Invoke();
    }

    partial void OnSelectedRigidBodyChanged(RigidBodyRowVm? value)
    {
        UpdateGizmoPivot();
        ViewportOptionsChanged?.Invoke();
    }

    partial void OnSelectedJointChanged(JointRowVm? value)
    {
        UpdateGizmoPivot();
        ViewportOptionsChanged?.Invoke();
    }

    partial void OnEnablePhysicsChanged(bool value) => Animation.Physics.Enabled = value;
    partial void OnEnableIkChanged(bool value) => Animation.EnableIk = value;

    partial void OnBrushModeChanged(WeightBrushMode value) => WeightBrush.Mode = value;
    partial void OnBrushW4ModeChanged(bool value) => WeightBrush.UseW4Mode = value;
    partial void OnBrushRadiusChanged(float value) => WeightBrush.RadiusPixels = value;
    partial void OnBrushStrengthChanged(float value) => WeightBrush.Strength = value;
    partial void OnBrushTargetWeightChanged(float value) => WeightBrush.TargetWeight = value;
    partial void OnBrushMirrorXChanged(bool value) => WeightBrush.MirrorX = value;

    public void ScrubVmdFrame(float frame)
    {
        Animation.Vmd.CurrentFrame = frame;
        Animation.Update(0f);
    }

    private void OnMorphSliderChanged(int morphIndex, float weight)
    {
        Animation.Morphs.SetWeight(morphIndex, weight);
        Animation.Morphs.Evaluate();
    }

    private void OnThumbnailReady(string fullPath, BitmapSource thumb)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            foreach (var row in Materials)
            {
                int ti = row.Model.TextureIndex;
                if ((uint)ti < (uint)GpuScene.ResolvedTexturePaths.Length &&
                    string.Equals(GpuScene.ResolvedTexturePaths[ti], fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    row.Thumbnail = thumb;
                }
            }
        });
    }

    private void OnUndoHistoryChanged(bool requiresFullRebuild)
    {
        if (requiresFullRebuild)
            RefreshAfterStructuralEdit(reloadTextures: false);
        else
            RefreshVerticesGpuOnly();
        RefreshUndoHistory();
        UpdateHeaderAndTitle();
    }

    private void RefreshUndoHistory()
    {
        UndoDepth = Undo.UndoCount;
        RedoDepth = Undo.RedoCount;
        UndoHistory.Clear();
        foreach (var entry in Undo.GetHistorySnapshot())
            UndoHistory.Add(entry);
        PerformUndoCommand.NotifyCanExecuteChanged();
        PerformRedoCommand.NotifyCanExecuteChanged();
    }

    private void UpdateHeaderAndTitle()
    {
        string name = string.IsNullOrWhiteSpace(Document.Info.Name) ? "未命名模型" : Document.Info.Name;
        string file = string.IsNullOrEmpty(Document.FilePath) ? "" : $" [{Path.GetFileName(Document.FilePath)}]";
        string dirty = Document.IsDirty ? " *" : "";
        WindowTitle = $"PmxStudio — {name}{file}{dirty}";
        PmxFormatBadge = $"PMX {Document.Header.Version:F1} · {(Document.Header.Encoding == PmxTextEncoding.Utf8 ? "UTF-8" : "UTF-16LE")} · 追加UV:{Document.Header.AdditionalVec4Count}";
        UpdateStatsSummary();
    }

    private void UpdateStatsSummary()
    {
        StatsSummary = $"顶点: {Document.Vertices.Length:N0}  |  面: {Document.FaceCount:N0}  |  材质: {Document.Materials.Count}  |  骨骼: {Document.Bones.Count}  |  表情: {Document.Morphs.Count}  |  刚体: {Document.RigidBodies.Count}  |  Joint: {Document.Joints.Count}";
    }

    public void Dispose()
    {
        AutoSave.Dispose();
        GpuScene.Dispose();
        DeviceManager.Dispose();
    }
}
