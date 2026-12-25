using System.Numerics;

namespace PmxStudio.Animation;

public static class MmdMath
{
    public static Quaternion SafeNormalize(Quaternion q)
    {
        float lenSq = q.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-10f)
            return Quaternion.Identity;
        return Quaternion.Normalize(q);
    }

    public static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-10f)
            return fallback;
        return v / MathF.Sqrt(lenSq);
    }

    /// <summary>
    /// Creates a row-vector rotation matrix matching MMD/PMX Euler radians (Z -> X -> Y).
    /// </summary>
    public static Matrix4x4 CreateEulerZxy(Vector3 eulerRad)
    {
        return Matrix4x4.CreateRotationZ(eulerRad.Z)
             * Matrix4x4.CreateRotationX(eulerRad.X)
             * Matrix4x4.CreateRotationY(eulerRad.Y);
    }

    public static Quaternion CreateQuaternionFromEulerZxy(Vector3 eulerRad)
    {
        return SafeNormalize(Quaternion.CreateFromRotationMatrix(CreateEulerZxy(eulerRad)));
    }

    /// <summary>
    /// Extracts XYZ Euler angles (radians) from a rotation matrix in Z-X-Y composition order.
    /// </summary>
    public static Vector3 ExtractEulerZxy(Matrix4x4 m)
    {
        // For row-vector R = Rz * Rx * Ry:
        // m.M32 = -sin(rx) (check: Rz*Rx*Ry -> row3 col2 = -sin(rx))
        float sinX = Math.Clamp(-m.M32, -1f, 1f);
        float rx = MathF.Asin(sinX);
        float ry, rz;
        if (MathF.Abs(sinX) < 0.9999f)
        {
            ry = MathF.Atan2(m.M31, m.M33);
            rz = MathF.Atan2(m.M12, m.M22);
        }
        else
        {
            ry = MathF.Atan2(-m.M13, m.M11);
            rz = 0f;
        }
        return new Vector3(rx, ry, rz);
    }

    public static Vector3 ExtractEulerZxy(Quaternion q)
    {
        return ExtractEulerZxy(Matrix4x4.CreateFromQuaternion(SafeNormalize(q)));
    }

    public static Matrix4x4 CreateLookAtLH(Vector3 eye, Vector3 target, Vector3 up)
    {
        Vector3 zAxis = SafeNormalize(target - eye, Vector3.UnitZ);
        Vector3 xAxis = SafeNormalize(Vector3.Cross(up, zAxis), Vector3.UnitX);
        Vector3 yAxis = Vector3.Cross(zAxis, xAxis);

        return new Matrix4x4(
            xAxis.X, yAxis.X, zAxis.X, 0f,
            xAxis.Y, yAxis.Y, zAxis.Y, 0f,
            xAxis.Z, yAxis.Z, zAxis.Z, 0f,
            -Vector3.Dot(xAxis, eye), -Vector3.Dot(yAxis, eye), -Vector3.Dot(zAxis, eye), 1f);
    }

    public static Matrix4x4 CreatePerspectiveFovLH(float fovYRad, float aspect, float nearZ, float farZ)
    {
        float yScale = 1f / MathF.Tan(fovYRad * 0.5f);
        float xScale = yScale / MathF.Max(0.01f, aspect);
        float range = farZ / (farZ - nearZ);

        return new Matrix4x4(
            xScale, 0f, 0f, 0f,
            0f, yScale, 0f, 0f,
            0f, 0f, range, 1f,
            0f, 0f, -nearZ * range, 0f);
    }

    public static Matrix4x4 CreateOrthographicLH(float width, float height, float nearZ, float farZ)
    {
        float range = 1f / (farZ - nearZ);
        return new Matrix4x4(
            2f / MathF.Max(0.001f, width), 0f, 0f, 0f,
            0f, 2f / MathF.Max(0.001f, height), 0f, 0f,
            0f, 0f, range, 0f,
            0f, 0f, -nearZ * range, 1f);
    }

    public static Quaternion ShortestSlerp(Quaternion a, Quaternion b, float t)
    {
        if (Quaternion.Dot(a, b) < 0f)
            b = new Quaternion(-b.X, -b.Y, -b.Z, -b.W);
        return SafeNormalize(Quaternion.Slerp(a, b, t));
    }
}
