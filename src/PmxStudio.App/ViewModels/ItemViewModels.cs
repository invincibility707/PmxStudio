using System.Collections;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using PmxStudio.Core.Models;
using PmxStudio.Core.Tools;

namespace PmxStudio.App.ViewModels;

public sealed partial class MaterialRowVm : ObservableObject
{
    private bool _suppressVisibilityEvent;

    public int Index { get; }
    public PmxMaterial Model { get; private set; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _nameEnglish;
    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private BitmapSource? _thumbnail;
    [ObservableProperty] private string _textureName;
    [ObservableProperty] private int _faceCount;

    public MaterialRowVm(int index, PmxMaterial mat, IReadOnlyList<string> textures, BitmapSource? thumb)
    {
        Index = index;
        Model = mat;
        _name = mat.Name;
        _nameEnglish = mat.NameEnglish;
        _isVisible = mat.IsVisible;
        _thumbnail = thumb;
        _faceCount = mat.FaceVertexCount / 3;
        _textureName = (uint)mat.TextureIndex < (uint)textures.Count ? textures[mat.TextureIndex] : "(无贴图)";
    }

    public void SyncFromModel(PmxMaterial mat)
    {
        Model = mat;
        Name = mat.Name;
        NameEnglish = mat.NameEnglish;
        FaceCount = mat.FaceVertexCount / 3;
        SetVisibleSilently(mat.IsVisible);
    }

    public void SetVisibleSilently(bool visible)
    {
        _suppressVisibilityEvent = true;
        try
        {
            IsVisible = visible;
        }
        finally
        {
            _suppressVisibilityEvent = false;
        }
    }

    partial void OnIsVisibleChanged(bool value)
    {
        if (_suppressVisibilityEvent) return;
        VisibilityToggleRequested?.Invoke(Index, value);
    }

    public event Action<int, bool>? VisibilityToggleRequested;
}

public sealed partial class BoneRowVm : ObservableObject
{
    public int Index { get; }
    public PmxBone Model { get; }
    public string DisplayTitle => $"[{Index}] {Model.Name}";
    public string SubInfo => $"{(string.IsNullOrEmpty(Model.NameEnglish) ? "" : Model.NameEnglish + " · ")}父:{Model.ParentBoneIndex}{((Model.Flags & PmxBoneFlags.Ik) != 0 ? " · IK" : "")}";

    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private bool _isSelected;
    public ObservableCollection<BoneRowVm> Children { get; } = [];

    public BoneRowVm(int index, PmxBone bone)
    {
        Index = index;
        Model = bone;
    }
}

public sealed partial class MorphRowVm : ObservableObject
{
    public int Index { get; }
    public PmxMorph Model { get; }
    public string PanelName => Model.Panel switch
    {
        PmxMorphPanel.Eyebrow => "眉",
        PmxMorphPanel.Eye => "目",
        PmxMorphPanel.Mouth => "口",
        PmxMorphPanel.Other => "其它",
        _ => "系统"
    };
    public string TypeName => Model.Type.ToString();
    public int OffsetCount => Model.OffsetCount;

    [ObservableProperty] private float _previewWeight;

    public event Action<int, float>? PreviewWeightChanged;

    public MorphRowVm(int index, PmxMorph morph, float initialWeight = 0f)
    {
        Index = index;
        Model = morph;
        _previewWeight = initialWeight;
    }

    partial void OnPreviewWeightChanged(float value) => PreviewWeightChanged?.Invoke(Index, value);
}

public sealed record DisplayFrameRowVm(int Index, PmxDisplayFrame Model)
{
    public string Name => Model.Name;
    public int ElementCount => Model.Elements.Count;
    public string SpecialBadge => Model.IsSpecial ? "特殊" : "常规";
}

public sealed record RigidBodyRowVm(int Index, PmxRigidBody Model)
{
    public string Name => Model.Name;
    public string ModeLabel => Model.PhysicsMode switch
    {
        PmxRigidBodyPhysicsMode.FollowBone => "骨骼追踪",
        PmxRigidBodyPhysicsMode.Dynamic => "物理运算",
        _ => "物理+骨位对齐"
    };
    public string ShapeLabel => Model.Shape.ToString();
    public byte Group => Model.Group;
}

public sealed record JointRowVm(int Index, PmxJoint Model, int TotalRigidBodies)
{
    public string Name => Model.Name;
    public string LinkSummary => $"A:{Model.RigidBodyA} → B:{Model.RigidBodyB}";
    public bool IsBroken => Model.RigidBodyA < 0 || Model.RigidBodyA >= TotalRigidBodies ||
                            Model.RigidBodyB < 0 || Model.RigidBodyB >= TotalRigidBodies;
    public string StatusTag => IsBroken ? "⚠ 断链" : "正常";
}

public sealed record SoftBodyRowVm(int Index, PmxSoftBody Model)
{
    public string Name => Model.Name;
    public int MaterialIndex => Model.MaterialIndex;
    public float TotalMass => Model.TotalMass;
}

public sealed record DiagnosticRowVm(DiagnosticItem Item)
{
    public string SeverityBadge => Item.Severity switch
    {
        DiagnosticSeverity.Error => "严重",
        DiagnosticSeverity.Warning => "警告",
        _ => "提示"
    };
    public string SeverityColor => Item.Severity switch
    {
        DiagnosticSeverity.Error => "#EF4444",
        DiagnosticSeverity.Warning => "#F59E0B",
        _ => "#38BDF8"
    };
    public string Category => Item.Category;
    public string Title => Item.Title;
    public string Detail => Item.Detail;
    public bool CanAutoFix => Item.CanAutoFix;
}

public sealed record VertexRowProxy(int Index, Vector3 Position, Vector3 Normal, Vector2 Uv, PmxWeightType WeightType, int Bone0, float Weight0, float EdgeScale)
{
    public string PosText => $"{Position.X:F3}, {Position.Y:F3}, {Position.Z:F3}";
    public string UvText => $"{Uv.X:F3}, {Uv.Y:F3}";
    public string WeightText => $"{WeightType} (B{Bone0}:{Weight0:F2})";
}

/// <summary>
/// Zero-allocation virtualized IList over PmxDocument.Vertices so WPF DataGrid smoothly scrolls 300,000+ vertices.
/// </summary>
public sealed class VirtualVertexList(PmxDocument doc) : IList
{
    public int Count => doc.Vertices.Length;
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;

    public object? this[int index]
    {
        get
        {
            if ((uint)index >= (uint)doc.Vertices.Length) return null;
            ref readonly var v = ref doc.Vertices[index];
            return new VertexRowProxy(index, v.Position, v.Normal, v.Uv, v.WeightType, v.Bone0, v.Weight0, v.EdgeScale);
        }
        set => throw new NotSupportedException();
    }

    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public bool Contains(object? value) => value is VertexRowProxy p && (uint)p.Index < (uint)Count;
    public int IndexOf(object? value) => value is VertexRowProxy p ? p.Index : -1;
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();

    public void CopyTo(Array array, int index)
    {
        for (int i = 0; i < Count; i++) array.SetValue(this[i], index + i);
    }

    public IEnumerator GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }
}
