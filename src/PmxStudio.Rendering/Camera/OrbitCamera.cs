using System.Numerics;
using PmxStudio.Animation;

namespace PmxStudio.Rendering.Camera;

public enum CameraPreset
{
    Front,
    Back,
    Left,
    Right,
    Top,
    Bottom,
    Reset
}

public readonly struct Ray3D(Vector3 origin, Vector3 direction)
{
    public Vector3 Origin { get; } = origin;
    public Vector3 Direction { get; } = MmdMath.SafeNormalize(direction, Vector3.UnitZ);

    public Vector3 GetPoint(float t) => Origin + Direction * t;
}

public sealed class OrbitCamera
{
    public Vector3 Target { get; set; } = new(0f, 10f, 0f);
    public float Distance { get; set; } = 32f;
    public float Yaw { get; set; } = 0f;     // 0 = looking from -Z toward +Z (MMD front!)
    public float Pitch { get; set; } = 0.08f;
    public float FovYDegrees { get; set; } = 35f;
    public float NearPlane { get; set; } = 0.1f;
    public float FarPlane { get; set; } = 2000f;
    public bool IsOrthographic { get; set; }

    public Vector3 EyePosition
    {
        get
        {
            float cosPitch = MathF.Cos(Pitch);
            float sinPitch = MathF.Sin(Pitch);
            float sinYaw = MathF.Sin(Yaw);
            float cosYaw = MathF.Cos(Yaw);
            // Yaw=0 places camera at (0, 0, -Distance) facing +Z (MMD character front faces -Z)
            Vector3 offset = new(
                Distance * cosPitch * sinYaw,
                Distance * sinPitch,
                -Distance * cosPitch * cosYaw);
            return Target + offset;
        }
    }

    public Vector3 Forward => MmdMath.SafeNormalize(Target - EyePosition, Vector3.UnitZ);

    public Vector3 Right
    {
        get
        {
            Vector3 f = Forward;
            Vector3 up = MathF.Abs(f.Y) > 0.995f ? Vector3.UnitZ : Vector3.UnitY;
            return MmdMath.SafeNormalize(Vector3.Cross(up, f), Vector3.UnitX);
        }
    }

    public Vector3 Up => MmdMath.SafeNormalize(Vector3.Cross(Forward, Right), Vector3.UnitY);

    public Matrix4x4 GetViewMatrix()
    {
        Vector3 eye = EyePosition;
        Vector3 f = Forward;
        Vector3 up = MathF.Abs(f.Y) > 0.995f ? new Vector3(0, 0, f.Y > 0 ? -1 : 1) : Vector3.UnitY;
        return MmdMath.CreateLookAtLH(eye, Target, up);
    }

    public Matrix4x4 GetProjectionMatrix(float aspect)
    {
        aspect = MathF.Max(0.05f, aspect);
        if (IsOrthographic)
        {
            float orthoHeight = Distance * 2f * MathF.Tan(FovYDegrees * 0.5f * MathF.PI / 180f);
            return MmdMath.CreateOrthographicLH(orthoHeight * aspect, orthoHeight, NearPlane, FarPlane);
        }
        return MmdMath.CreatePerspectiveFovLH(FovYDegrees * MathF.PI / 180f, aspect, NearPlane, FarPlane);
    }

    public void Orbit(float deltaX, float deltaY, float sensitivity = 0.007f)
    {
        // Dragging right (deltaX > 0) turns the model's front to the right (moves camera toward -X => Yaw decreases)
        Yaw -= deltaX * sensitivity;
        Pitch = Math.Clamp(Pitch + deltaY * sensitivity, -1.52f, 1.52f);
    }

    public void Pan(float deltaX, float deltaY, float viewportHeight)
    {
        float worldHeight = Distance * 2f * MathF.Tan(FovYDegrees * 0.5f * MathF.PI / 180f);
        float scale = worldHeight / MathF.Max(1f, viewportHeight);
        Target -= Right * (deltaX * scale);
        Target += Up * (deltaY * scale);
    }

    public void Zoom(float wheelDelta)
    {
        float factor = MathF.Pow(0.88f, wheelDelta / 120f);
        Distance = Math.Clamp(Distance * factor, 0.5f, 500f);
    }

    public void FocusBounds(Vector3 center, float radius)
    {
        Target = center;
        float halfFov = FovYDegrees * 0.5f * MathF.PI / 180f;
        Distance = Math.Clamp(radius / MathF.Sin(halfFov) * 0.92f, 2f, 300f);
    }

    public void ApplyPreset(CameraPreset preset, Vector3? defaultCenter = null, float? defaultRadius = null)
    {
        switch (preset)
        {
            case CameraPreset.Front: Yaw = 0f; Pitch = 0f; break;
            case CameraPreset.Back: Yaw = MathF.PI; Pitch = 0f; break;
            case CameraPreset.Left: Yaw = -MathF.PI * 0.5f; Pitch = 0f; break;
            case CameraPreset.Right: Yaw = MathF.PI * 0.5f; Pitch = 0f; break;
            case CameraPreset.Top: Yaw = 0f; Pitch = 1.50f; break;
            case CameraPreset.Bottom: Yaw = 0f; Pitch = -1.50f; break;
            case CameraPreset.Reset:
                Yaw = 0f;
                Pitch = 0.05f;
                if (defaultCenter.HasValue && defaultRadius.HasValue)
                    FocusBounds(defaultCenter.Value, defaultRadius.Value);
                else
                {
                    Target = new Vector3(0f, 10f, 0f);
                    Distance = 32f;
                }
                break;
        }
    }

    public Ray3D ScreenPointToRay(float screenX, float screenY, float viewportWidth, float viewportHeight)
    {
        float w = MathF.Max(1f, viewportWidth);
        float h = MathF.Max(1f, viewportHeight);
        float ndcX = (2f * screenX / w) - 1f;
        float ndcY = 1f - (2f * screenY / h);

        Matrix4x4 vp = GetViewMatrix() * GetProjectionMatrix(w / h);
        if (!Matrix4x4.Invert(vp, out Matrix4x4 invVp))
            return new Ray3D(EyePosition, Forward);

        Vector4 nearClip = new(ndcX, ndcY, 0f, 1f);
        Vector4 farClip = new(ndcX, ndcY, 1f, 1f);

        Vector4 nearW = Vector4.Transform(nearClip, invVp);
        Vector4 farW = Vector4.Transform(farClip, invVp);
        Vector3 nearPos = new Vector3(nearW.X, nearW.Y, nearW.Z) / MathF.Max(1e-6f, MathF.Abs(nearW.W)) * MathF.Sign(nearW.W == 0 ? 1 : nearW.W);
        Vector3 farPos = new Vector3(farW.X, farW.Y, farW.Z) / MathF.Max(1e-6f, MathF.Abs(farW.W)) * MathF.Sign(farW.W == 0 ? 1 : farW.W);

        return new Ray3D(nearPos, farPos - nearPos);
    }

    public bool TryProjectToScreen(Vector3 worldPos, float viewportWidth, float viewportHeight, out Vector2 screenPos, out float ndcZ)
    {
        float w = MathF.Max(1f, viewportWidth);
        float h = MathF.Max(1f, viewportHeight);
        Matrix4x4 vp = GetViewMatrix() * GetProjectionMatrix(w / h);
        Vector4 clip = Vector4.Transform(new Vector4(worldPos, 1f), vp);

        if (clip.W <= 1e-5f)
        {
            screenPos = Vector2.Zero;
            ndcZ = -1f;
            return false;
        }

        float invW = 1f / clip.W;
        float nx = clip.X * invW;
        float ny = clip.Y * invW;
        ndcZ = clip.Z * invW;

        screenPos = new Vector2((nx * 0.5f + 0.5f) * w, (0.5f - ny * 0.5f) * h);
        return ndcZ >= 0f && ndcZ <= 1f;
    }
}
