using System.Numerics;
using PmxStudio.Core.Models;
using PmxStudio.Core.Tools;
using PmxStudio.Core.Undo;
using Xunit;

namespace PmxStudio.Core.Tests;

public sealed class UndoCompletenessRegressionTests
{
    [Fact]
    public void UndoManager_PeekDescriptionsAndMultiStepJump_RemainConsistent()
    {
        var undo = new UndoManager();
        int value = 0;

        undo.ExecuteAndPush(new DelegateUndoCommand("Step 1", () => value = 10, () => value = 0));
        undo.ExecuteAndPush(new DelegateUndoCommand("Step 2", () => value = 20, () => value = 10));
        undo.ExecuteAndPush(new DelegateUndoCommand("Step 3", () => value = 30, () => value = 20));

        Assert.Equal(30, value);
        Assert.Equal("Step 3", undo.PeekUndoDescription());
        Assert.Null(undo.PeekRedoDescription());

        Assert.True(undo.Undo());
        Assert.Equal(20, value);
        Assert.Equal("Step 2", undo.PeekUndoDescription());
        Assert.Equal("Step 3", undo.PeekRedoDescription());

        // Pushing a new command truncates Redo tail cleanly
        undo.ExecuteAndPush(new DelegateUndoCommand("Branch 2B", () => value = 25, () => value = 20));
        Assert.Equal(25, value);
        Assert.False(undo.CanRedo);
        Assert.Equal("Branch 2B", undo.PeekUndoDescription());

        Assert.True(undo.Undo());
        Assert.Equal(20, value);
        Assert.True(undo.Undo());
        Assert.Equal(10, value);
        Assert.True(undo.Undo());
        Assert.Equal(0, value);
        Assert.False(undo.CanUndo);
        Assert.False(undo.Undo());
    }

    [Fact]
    public void MaterialVisibilityAndPropertyEdits_UndoAndRedoRestoreExactState()
    {
        var doc = PmxRoundTripAndPerformanceTests.CreateRichSyntheticPmx21();
        var undo = new UndoManager();

        // 1. Visibility toggle undo/redo
        bool beforeVis = doc.Materials[0].IsVisible;
        undo.ExecuteAndPush(new DelegateUndoCommand(
            "隐藏材质",
            () => doc.Materials[0].IsVisible = false,
            () => doc.Materials[0].IsVisible = beforeVis));
        Assert.False(doc.Materials[0].IsVisible);

        // 2. Material alpha + flags edit undo/redo
        var matBefore = doc.Materials[0].Clone();
        var matAfter = doc.Materials[0].Clone();
        matAfter.Diffuse = new Vector4(0.5f, 0.5f, 0.5f, 0.25f);
        matAfter.DrawFlags &= ~PmxMaterialDrawFlags.DrawEdge;

        undo.ExecuteAndPush(new DelegateUndoCommand(
            "调整材质属性",
            () => doc.Materials[0] = matAfter.Clone(),
            () => doc.Materials[0] = matBefore.Clone()));

        Assert.Equal(0.25f, doc.Materials[0].Diffuse.W, 4);
        Assert.Equal(0, (int)(doc.Materials[0].DrawFlags & PmxMaterialDrawFlags.DrawEdge));

        // Undo material property edit
        Assert.True(undo.Undo());
        Assert.Equal(1f, doc.Materials[0].Diffuse.W, 4);
        Assert.NotEqual(0, (int)(doc.Materials[0].DrawFlags & PmxMaterialDrawFlags.DrawEdge));

        // Undo visibility toggle
        Assert.True(undo.Undo());
        Assert.True(doc.Materials[0].IsVisible);

        // Redo both
        Assert.True(undo.Redo());
        Assert.False(doc.Materials[0].IsVisible);
        Assert.True(undo.Redo());
        Assert.Equal(0.25f, doc.Materials[0].Diffuse.W, 4);
    }

    [Fact]
    public void StructuralDeleteMaterial_UndoRestoresExactVerticesIndicesAndMorphs()
    {
        var doc = PmxRoundTripAndPerformanceTests.CreateRichSyntheticPmx21();
        var undo = new UndoManager();

        int origVerts = doc.Vertices.Length;
        int origIndices = doc.Indices.Length;
        int origMats = doc.Materials.Count;

        var before = doc.DeepClone();
        ModelingOperations.DeleteMaterialsAndOrphans(doc, [0]);
        var after = doc.DeepClone();
        undo.PushAlreadyExecuted(new DocumentSnapshotCommand(doc, "删除材质", before, after));

        Assert.Empty(doc.Materials);
        Assert.Empty(doc.Vertices);

        Assert.True(undo.Undo());
        Assert.Equal(origMats, doc.Materials.Count);
        Assert.Equal(origVerts, doc.Vertices.Length);
        Assert.Equal(origIndices, doc.Indices.Length);
        Assert.Single(doc.Morphs[0].VertexOffsets);
    }
}
