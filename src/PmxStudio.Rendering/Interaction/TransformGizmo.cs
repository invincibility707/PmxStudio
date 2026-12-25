using System.Numerics;
using PmxStudio.Animation;
using PmxStudio.Rendering.Camera;

namespace PmxStudio.Rendering.Interaction;

public enum GizmoMode
{
    Translate,
    Rotate,
    Scale
}

public enum GizmoAxis
{
    None,
    X,
    Y,
    Z
}

public sealed class TransformGizmo
{
    public GizmoMode Mode { get; set; } = GizmoMode.Translate;
    public bool LocalSpace { get; set; }
    public bool Visible { get; set; } = true;
    public Vector3 Pivot { get; set; }
    public Quaternion Orientation { get; set; } = Quaternion.Identity;
    public GizmoAxis HoveredAxis { get; private set; } = GizmoAxis.None;
    public GizmoAxis ActiveAxis { get; private set; } = GizmoAxis.None;
    public bool IsDragging => ActiveAxis != GizmoAxis.None;

    private Vector3 _dragStartHit;
    private Vector3 _dragAxisDir;
    private Vector3 _dragPlaneNormal;
    private Vector2 _dragStartScreen;
    private float _currentGizmoScale = 2f;

    public float ComputeWorldScale(OrbitCamera camera)
    {
        float dist = MathF.Max(1f, Vector3.Distance(camera.EyePosition, Pivot));
        _currentGizmoScale = dist * 0.14f;
        return _currentGizmoScale;
    }

    public Vector3 GetAxisDirection(GizmoAxis axis)
    {
        Vector3 dir = axis switch
        {
            GizmoAxis.X => Vector3.UnitX,
            GizmoAxis.Y => Vector3.UnitY,
            GizmoAxis.Z => Vector3.UnitZ,
            _ => Vector3.UnitY
        };
        return LocalSpace ? MmdMath.SafeNormalize(Vector3.Transform(dir, Orientation), dir) : dir;
    }

    public GizmoAxis HitTest(OrbitCamera camera, Vector2 screenPos, float viewportW, float viewportH)
    {
        if (!Visible)
        {
            HoveredAxis = GizmoAxis.None;
            return GizmoAxis.None;
        }

        float scale = ComputeWorldScale(camera);
        if (!camera.TryProjectToScreen(Pivot, viewportW, viewportH, out Vector2 origin2D, out _))
        {
            HoveredAxis = GizmoAxis.None;
            return GizmoAxis.None;
        }

        GizmoAxis best = GizmoAxis.None;
        float bestDist = Mode == GizmoMode.Rotate ? 14f : 12f;

        foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
        {
            Vector3 dir = GetAxisDirection(axis);
            if (Mode == GizmoMode.Rotate)
            {
                // Sample ring circle in 2D screen space
                Vector3 u = MmdMath.SafeNormalize(
                    MathF.Abs(dir.Y) < 0.9f ? Vector3.Cross(dir, Vector3.UnitY) : Vector3.Cross(dir, Vector3.UnitX),
                    Vector3.UnitX);
                Vector3 v = Vector3.Cross(dir, u);
                const int segs = 24;
                for (int i = 0; i < segs; i++)
                {
                    float a0 = i * (MathF.Tau / segs);
                    float a1 = (i + 1) * (MathF.Tau / segs);
                    Vector3 p0 = Pivot + (u * MathF.Cos(a0) + v * MathF.Sin(a0)) * scale;
                    Vector3 p1 = Pivot + (u * MathF.Cos(a1) + v * MathF.Sin(a1)) * scale;
                    if (camera.TryProjectToScreen(p0, viewportW, viewportH, out Vector2 s0, out _) &&
                        camera.TryProjectToScreen(p1, viewportW, viewportH, out Vector2 s1, out _))
                    {
                        float d = DistancePointToSegment2D(screenPos, s0, s1);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            best = axis;
                        }
                    }
                }
            }
            else
            {
                Vector3 endW = Pivot + dir * scale;
                if (camera.TryProjectToScreen(endW, viewportW, viewportH, out Vector2 end2D, out _))
                {
                    float d = DistancePointToSegment2D(screenPos, origin2D, end2D);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = axis;
                    }
                }
            }
        }

        HoveredAxis = best;
        return best;
    }

    public bool BeginDrag(OrbitCamera camera, Vector2 screenPos, float viewportW, float viewportH)
    {
        var axis = HitTest(camera, screenPos, viewportW, viewportH);
        if (axis == GizmoAxis.None) return false;

        ActiveAxis = axis;
        _dragAxisDir = GetAxisDirection(axis);
        _dragStartScreen = screenPos;

        // Build best drag plane containing _dragAxisDir facing the camera
        Vector3 camDir = camera.Forward;
        Vector3 tangent = Vector3.Cross(_dragAxisDir, camDir);
        _dragPlaneNormal = tangent.LengthSquared() > 1e-5f
            ? MmdMath.SafeNormalize(Vector3.Cross(_dragAxisDir, tangent), camDir)
            : MmdMath.SafeNormalize(camDir, Vector3.UnitZ);

        var ray = camera.ScreenPointToRay(screenPos.X, screenPos.Y, viewportW, viewportH);
        _dragStartHit = IntersectPlane(ray, Pivot, _dragPlaneNormal, out Vector3 hit) ? hit : Pivot;
        return true;
    }

    public (Vector3 TranslationDelta, Quaternion RotationDelta, Vector3 ScaleDelta) UpdateDrag(
        OrbitCamera camera,
        Vector2 screenPos,
        float viewportW,
        float viewportH)
    {
        if (ActiveAxis == GizmoAxis.None)
            return (Vector3.Zero, Quaternion.Identity, Vector3.One);

        if (Mode == GizmoMode.Rotate)
        {
            float dx = (screenPos.X - _dragStartScreen.X) - (screenPos.Y - _dragStartScreen.Y) * 0.5f;
            float angle = dx * 0.012f;
            Quaternion q = Quaternion.CreateFromAxisAngle(_dragAxisDir, angle);
            return (Vector3.Zero, MmdMath.SafeNormalize(q), Vector3.One);
        }

        var ray = camera.ScreenPointToRay(screenPos.X, screenPos.Y, viewportW, viewportH);
        if (!IntersectPlane(ray, Pivot, _dragPlaneNormal, out Vector3 hit))
            return (Vector3.Zero, Quaternion.Identity, Vector3.One);

        float proj = Vector3.Dot(hit - _dragStartHit, _dragAxisDir);

        if (Mode == GizmoMode.Translate)
        {
            return (_dragAxisDir * proj, Quaternion.Identity, Vector3.One);
        }

        // Scale mode
        float factor = MathF.Max(0.05f, 1f + proj / MathF.Max(0.5f, _currentGizmoScale));
        Vector3 scaleVec = ActiveAxis switch
        {
            GizmoAxis.X => new Vector3(factor, 1f, 1f),
            GizmoAxis.Y => new Vector3(1f, factor, 1f),
            GizmoAxis.Z => new Vector3(1f, 1f, factor),
            _ => Vector3.One
        };
        return (Vector3.Zero, Quaternion.Identity, scaleVec);
    }

    public void EndDrag()
    {
        ActiveAxis = GizmoAxis.None;
    }

    private static bool IntersectPlane(Ray3D ray, Vector3 planePoint, Vector3 planeNormal, out Vector3 hit)
    {
        float denom = Vector3.Dot(ray.Direction, planeNormal);
        if (MathF.Abs(denom) < 1e-6f)
        {
            hit = planePoint;
            return false;
        }
        float t = Vector3.Dot(planePoint - ray.Origin, planeNormal) / denom;
        hit = ray.GetPoint(t);
        return true;
    }

    private static float DistancePointToSegment2D(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-6f) return Vector2.Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }
}
