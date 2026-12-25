using PmxStudio.App.Controls;
using PmxStudio.App.ViewModels;

namespace PmxStudio.App.Input;

public enum KeymapPreset
{
    PmxEditorClassic,
    BlenderModern
}

public enum CameraDragAction
{
    None,
    Orbit,
    Pan
}

public static class KeymapService
{
    public static CameraDragAction ResolveCameraDrag(KeymapPreset preset, WorkspaceMode mode, ViewportPointerEvent e)
    {
        // In View mode, both Left-drag and Right-drag orbit smoothly; Middle-drag or Shift+drag pans.
        if (mode == WorkspaceMode.View)
        {
            if (e.MiddleDown || (e.Shift && (e.LeftDown || e.RightDown))) return CameraDragAction.Pan;
            if (e.LeftDown || e.RightDown) return CameraDragAction.Orbit;
            return CameraDragAction.None;
        }

        if (preset == KeymapPreset.PmxEditorClassic)
        {
            if (e.RightDown && !e.Shift) return CameraDragAction.Orbit;
            if (e.MiddleDown || (e.RightDown && e.Shift)) return CameraDragAction.Pan;
            return CameraDragAction.None;
        }

        // Blender / Modern DCC preset in edit modes
        if (e.MiddleDown && !e.Shift) return CameraDragAction.Orbit;
        if (e.MiddleDown && e.Shift) return CameraDragAction.Pan;
        if (e.Alt && e.LeftDown) return CameraDragAction.Orbit;
        if (e.RightDown && !e.Ctrl && !e.Shift) return CameraDragAction.Orbit;
        return CameraDragAction.None;
    }

    public static string GetPresetSummary(KeymapPreset preset) => preset == KeymapPreset.PmxEditorClassic
        ? "PE 经典键位: 查看模式左/右键皆可旋转 · 编辑模式右键旋转/中键平移 · 悬停滚轮缩放 · 2框选/3套索 · Ctrl+Q恢复选区"
        : "Blender 现代键位: 查看模式左/右键皆可旋转 · 编辑模式中键/Alt+左键旋转 · Shift+中键平移 · G移/R旋/S缩";
}
