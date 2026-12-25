using System.Numerics;
using PmxStudio.Core.Models;
using PmxStudio.Rendering.Camera;

namespace PmxStudio.Rendering.Picking;

public readonly struct PickHit(int faceIndex, int materialIndex, int nearestVertexIndex, float distance, Vector3 worldPoint)
{
    public int FaceIndex { get; } = faceIndex;
    public int MaterialIndex { get; } = materialIndex;
    public int NearestVertexIndex { get; } = nearestVertexIndex;
    public float Distance { get; } = distance;
    public Vector3 WorldPoint { get; } = worldPoint;
}

public sealed class SpatialPicker
{
    private struct BvhNode
    {
        public Vector3 Min;
        public Vector3 Max;
        public int LeftOrStart; // >= 0: left child; < 0: -(start + 1)
        public int RightOrCount;
        public bool IsLeaf => LeftOrStart < 0;
        public int Start => -LeftOrStart - 1;
    }

    private BvhNode[] _nodes = [];
    private int[] _faceOrder = [];
    private int[] _faceToMaterial = [];
    private volatile bool _isReady;

    public bool IsReady => _isReady;

    public void Build(PmxDocument doc)
    {
        _isReady = false;
        int faceCount = doc.Indices.Length / 3;
        if (faceCount == 0 || doc.Vertices.Length == 0)
        {
            _nodes = [];
            _faceOrder = [];
            _faceToMaterial = [];
            _isReady = true;
            return;
        }

        // Precompute face -> material map for O(1) lookup
        var faceToMat = new int[faceCount];
        int offset = 0;
        for (int m = 0; m < doc.Materials.Count; m++)
        {
            int count = doc.Materials[m].FaceVertexCount / 3;
            for (int k = 0; k < count && offset + k < faceCount; k++)
                faceToMat[offset + k] = m;
            offset += count;
        }

        var faceOrder = new int[faceCount];
        var centroids = new Vector3[faceCount];
        var mins = new Vector3[faceCount];
        var maxs = new Vector3[faceCount];

        for (int f = 0; f < faceCount; f++)
        {
            faceOrder[f] = f;
            int i0 = doc.Indices[f * 3];
            int i1 = doc.Indices[f * 3 + 1];
            int i2 = doc.Indices[f * 3 + 2];
            if ((uint)i0 >= (uint)doc.Vertices.Length || (uint)i1 >= (uint)doc.Vertices.Length || (uint)i2 >= (uint)doc.Vertices.Length)
                continue;
            Vector3 p0 = doc.Vertices[i0].Position;
            Vector3 p1 = doc.Vertices[i1].Position;
            Vector3 p2 = doc.Vertices[i2].Position;
            mins[f] = Vector3.Min(p0, Vector3.Min(p1, p2));
            maxs[f] = Vector3.Max(p0, Vector3.Max(p1, p2));
            centroids[f] = (p0 + p1 + p2) * (1f / 3f);
        }

        var nodes = new List<BvhNode>(faceCount);
        BuildRecursive(nodes, faceOrder, centroids, mins, maxs, 0, faceCount);

        _faceToMaterial = faceToMat;
        _faceOrder = faceOrder;
        _nodes = [.. nodes];
        _isReady = true;
    }

    public Task BuildAsync(PmxDocument doc) => Task.Run(() => Build(doc));

    private static int BuildRecursive(
        List<BvhNode> nodes,
        int[] order,
        Vector3[] centroids,
        Vector3[] mins,
        Vector3[] maxs,
        int start,
        int count)
    {
        int nodeIdx = nodes.Count;
        Vector3 bMin = new(float.MaxValue);
        Vector3 bMax = new(float.MinValue);
        Vector3 cMin = new(float.MaxValue);
        Vector3 cMax = new(float.MinValue);

        for (int i = start; i < start + count; i++)
        {
            int f = order[i];
            bMin = Vector3.Min(bMin, mins[f]);
            bMax = Vector3.Max(bMax, maxs[f]);
            cMin = Vector3.Min(cMin, centroids[f]);
            cMax = Vector3.Max(cMax, centroids[f]);
        }

        if (count <= 8)
        {
            nodes.Add(new BvhNode { Min = bMin, Max = bMax, LeftOrStart = -(start + 1), RightOrCount = count });
            return nodeIdx;
        }

        Vector3 extent = cMax - cMin;
        int axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : (extent.Y >= extent.Z ? 1 : 2);
        float split = axis switch
        {
            0 => (cMin.X + cMax.X) * 0.5f,
            1 => (cMin.Y + cMax.Y) * 0.5f,
            _ => (cMin.Z + cMax.Z) * 0.5f
        };

        int mid = Partition(order, centroids, start, count, axis, split);
        if (mid == start || mid == start + count)
            mid = start + count / 2;

        nodes.Add(default);
        int left = BuildRecursive(nodes, order, centroids, mins, maxs, start, mid - start);
        int right = BuildRecursive(nodes, order, centroids, mins, maxs, mid, start + count - mid);
        nodes[nodeIdx] = new BvhNode { Min = bMin, Max = bMax, LeftOrStart = left, RightOrCount = right };
        return nodeIdx;
    }

    private static int Partition(int[] order, Vector3[] centroids, int start, int count, int axis, float split)
    {
        int i = start;
        int j = start + count - 1;
        while (i <= j)
        {
            float c = axis switch
            {
                0 => centroids[order[i]].X,
                1 => centroids[order[i]].Y,
                _ => centroids[order[i]].Z
            };
            if (c < split) i++;
            else
            {
                (order[i], order[j]) = (order[j], order[i]);
                j--;
            }
        }
        return i;
    }

    public bool TryPickMesh(Ray3D ray, PmxDocument doc, out PickHit hit)
    {
        hit = default;
        if (!_isReady || _nodes.Length == 0) return false;

        float bestT = float.MaxValue;
        int bestFace = -1;
        int bestVert = -1;
        int bestMat = -1;
        Vector3 bestPoint = Vector3.Zero;

        Vector3 invDir = new(
            MathF.Abs(ray.Direction.X) > 1e-8f ? 1f / ray.Direction.X : 1e8f,
            MathF.Abs(ray.Direction.Y) > 1e-8f ? 1f / ray.Direction.Y : 1e8f,
            MathF.Abs(ray.Direction.Z) > 1e-8f ? 1f / ray.Direction.Z : 1e8f);

        Span<int> stack = stackalloc int[64];
        int sp = 0;
        stack[sp++] = 0;

        while (sp > 0)
        {
            int ni = stack[--sp];
            ref readonly var node = ref _nodes[ni];
            if (!RayIntersectsAabb(ray.Origin, invDir, node.Min, node.Max, bestT))
                continue;

            if (node.IsLeaf)
            {
                int start = node.Start;
                int end = start + node.RightOrCount;
                for (int k = start; k < end; k++)
                {
                    int f = _faceOrder[k];
                    int matIdx = _faceToMaterial[f];
                    if ((uint)matIdx < (uint)doc.Materials.Count && !doc.Materials[matIdx].IsVisible)
                        continue;

                    int i0 = doc.Indices[f * 3];
                    int i1 = doc.Indices[f * 3 + 1];
                    int i2 = doc.Indices[f * 3 + 2];
                    Vector3 v0 = doc.Vertices[i0].Position;
                    Vector3 v1 = doc.Vertices[i1].Position;
                    Vector3 v2 = doc.Vertices[i2].Position;

                    if (RayIntersectsTriangle(ray.Origin, ray.Direction, v0, v1, v2, out float t) && t < bestT)
                    {
                        bestT = t;
                        bestFace = f;
                        bestMat = matIdx;
                        bestPoint = ray.GetPoint(t);
                        float d0 = Vector3.DistanceSquared(bestPoint, v0);
                        float d1 = Vector3.DistanceSquared(bestPoint, v1);
                        float d2 = Vector3.DistanceSquared(bestPoint, v2);
                        bestVert = d0 <= d1 && d0 <= d2 ? i0 : (d1 <= d2 ? i1 : i2);
                    }
                }
            }
            else if (sp + 2 <= stack.Length)
            {
                stack[sp++] = node.LeftOrStart;
                stack[sp++] = node.RightOrCount;
            }
        }

        if (bestFace < 0) return false;
        hit = new PickHit(bestFace, bestMat, bestVert, bestT, bestPoint);
        return true;
    }

    public static int PickBone(
        OrbitCamera camera,
        Vector2 screenPos,
        float viewportW,
        float viewportH,
        PmxDocument doc,
        Matrix4x4[]? boneWorldMatrices = null,
        float maxPixelRadius = 18f)
    {
        int best = -1;
        float bestDistSq = maxPixelRadius * maxPixelRadius;

        for (int i = 0; i < doc.Bones.Count; i++)
        {
            Vector3 p = boneWorldMatrices != null && i < boneWorldMatrices.Length
                ? boneWorldMatrices[i].Translation
                : doc.Bones[i].Position;

            if (!camera.TryProjectToScreen(p, viewportW, viewportH, out Vector2 sp, out _))
                continue;

            float d2 = Vector2.DistanceSquared(screenPos, sp);
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = i;
            }
        }
        return best;
    }

    public static int PickRigidBody(
        OrbitCamera camera,
        Vector2 screenPos,
        float viewportW,
        float viewportH,
        PmxDocument doc,
        float maxPixelRadius = 22f)
    {
        int best = -1;
        float bestDistSq = maxPixelRadius * maxPixelRadius;
        for (int i = 0; i < doc.RigidBodies.Count; i++)
        {
            if (!camera.TryProjectToScreen(doc.RigidBodies[i].Position, viewportW, viewportH, out Vector2 sp, out _))
                continue;
            float d2 = Vector2.DistanceSquared(screenPos, sp);
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = i;
            }
        }
        return best;
    }

    public static int PickJoint(
        OrbitCamera camera,
        Vector2 screenPos,
        float viewportW,
        float viewportH,
        PmxDocument doc,
        float maxPixelRadius = 18f)
    {
        int best = -1;
        float bestDistSq = maxPixelRadius * maxPixelRadius;
        for (int i = 0; i < doc.Joints.Count; i++)
        {
            if (!camera.TryProjectToScreen(doc.Joints[i].Position, viewportW, viewportH, out Vector2 sp, out _))
                continue;
            float d2 = Vector2.DistanceSquared(screenPos, sp);
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = i;
            }
        }
        return best;
    }

    public static HashSet<int> SelectVerticesInRect(
        OrbitCamera camera,
        Vector2 minScreen,
        Vector2 maxScreen,
        float viewportW,
        float viewportH,
        PmxDocument doc,
        bool frontFacingOnly)
    {
        var visibleMask = BuildVisibleVertexMask(doc);
        var result = new HashSet<int>();
        Vector3 eye = camera.EyePosition;

        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            if (!visibleMask[i]) continue;
            ref readonly var v = ref doc.Vertices[i];
            if (frontFacingOnly && Vector3.Dot(v.Normal, eye - v.Position) < -0.05f)
                continue;
            if (!camera.TryProjectToScreen(v.Position, viewportW, viewportH, out Vector2 sp, out _))
                continue;
            if (sp.X >= minScreen.X && sp.X <= maxScreen.X && sp.Y >= minScreen.Y && sp.Y <= maxScreen.Y)
                result.Add(i);
        }
        return result;
    }

    public static HashSet<int> SelectVerticesInLasso(
        OrbitCamera camera,
        IReadOnlyList<Vector2> polygon,
        float viewportW,
        float viewportH,
        PmxDocument doc,
        bool frontFacingOnly)
    {
        var result = new HashSet<int>();
        if (polygon.Count < 3) return result;

        Vector2 bMin = new(float.MaxValue);
        Vector2 bMax = new(float.MinValue);
        for (int i = 0; i < polygon.Count; i++)
        {
            bMin = Vector2.Min(bMin, polygon[i]);
            bMax = Vector2.Max(bMax, polygon[i]);
        }

        var visibleMask = BuildVisibleVertexMask(doc);
        Vector3 eye = camera.EyePosition;

        for (int i = 0; i < doc.Vertices.Length; i++)
        {
            if (!visibleMask[i]) continue;
            ref readonly var v = ref doc.Vertices[i];
            if (frontFacingOnly && Vector3.Dot(v.Normal, eye - v.Position) < -0.05f)
                continue;
            if (!camera.TryProjectToScreen(v.Position, viewportW, viewportH, out Vector2 sp, out _))
                continue;
            if (sp.X < bMin.X || sp.X > bMax.X || sp.Y < bMin.Y || sp.Y > bMax.Y)
                continue;
            if (PointInPolygon(sp, polygon))
                result.Add(i);
        }
        return result;
    }

    public static bool[] BuildVisibleVertexMask(PmxDocument doc)
    {
        var mask = new bool[doc.Vertices.Length];
        int offset = 0;
        foreach (var mat in doc.Materials)
        {
            int end = Math.Min(doc.Indices.Length, offset + mat.FaceVertexCount);
            if (mat.IsVisible)
            {
                for (int i = offset; i < end; i++)
                {
                    int vi = doc.Indices[i];
                    if ((uint)vi < (uint)mask.Length)
                        mask[vi] = true;
                }
            }
            offset += mat.FaceVertexCount;
        }
        return mask;
    }

    private static bool PointInPolygon(Vector2 p, IReadOnlyList<Vector2> poly)
    {
        bool inside = false;
        int n = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            Vector2 pi = poly[i];
            Vector2 pj = poly[j];
            if (((pi.Y > p.Y) != (pj.Y > p.Y)) &&
                (p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y + 1e-7f) + pi.X))
            {
                inside = !inside;
            }
        }
        return inside;
    }

    private static bool RayIntersectsAabb(Vector3 origin, Vector3 invDir, Vector3 min, Vector3 max, float maxT)
    {
        float tx1 = (min.X - origin.X) * invDir.X;
        float tx2 = (max.X - origin.X) * invDir.X;
        float tmin = MathF.Min(tx1, tx2);
        float tmax = MathF.Max(tx1, tx2);

        float ty1 = (min.Y - origin.Y) * invDir.Y;
        float ty2 = (max.Y - origin.Y) * invDir.Y;
        tmin = MathF.Max(tmin, MathF.Min(ty1, ty2));
        tmax = MathF.Min(tmax, MathF.Max(ty1, ty2));

        float tz1 = (min.Z - origin.Z) * invDir.Z;
        float tz2 = (max.Z - origin.Z) * invDir.Z;
        tmin = MathF.Max(tmin, MathF.Min(tz1, tz2));
        tmax = MathF.Min(tmax, MathF.Max(tz1, tz2));

        return tmax >= MathF.Max(0f, tmin) && tmin <= maxT;
    }

    private static bool RayIntersectsTriangle(Vector3 orig, Vector3 dir, Vector3 v0, Vector3 v1, Vector3 v2, out float t)
    {
        t = 0f;
        Vector3 e1 = v1 - v0;
        Vector3 e2 = v2 - v0;
        Vector3 h = Vector3.Cross(dir, e2);
        float a = Vector3.Dot(e1, h);
        if (MathF.Abs(a) < 1e-7f) return false;

        float f = 1f / a;
        Vector3 s = orig - v0;
        float u = f * Vector3.Dot(s, h);
        if (u < 0f || u > 1f) return false;

        Vector3 q = Vector3.Cross(s, e1);
        float v = f * Vector3.Dot(dir, q);
        if (v < 0f || u + v > 1f) return false;

        t = f * Vector3.Dot(e2, q);
        return t > 1e-5f;
    }
}
