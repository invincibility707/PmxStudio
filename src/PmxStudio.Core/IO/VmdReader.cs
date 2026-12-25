using System.Numerics;
using System.Text;

namespace PmxStudio.Core.IO;

public sealed class VmdMotion
{
    public string ModelName { get; set; } = string.Empty;
    public Dictionary<string, List<VmdBoneFrame>> BoneTracks { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<VmdMorphFrame>> MorphTracks { get; } = new(StringComparer.Ordinal);
    public int MaxFrame { get; set; }
}

public readonly struct VmdBezierCurve
{
    public readonly float X1, Y1, X2, Y2;

    public VmdBezierCurve(byte x1, byte y1, byte x2, byte y2)
    {
        X1 = x1 / 127f;
        Y1 = y1 / 127f;
        X2 = x2 / 127f;
        Y2 = y2 / 127f;
    }

    public static VmdBezierCurve Linear => new(20, 20, 107, 107);

    public float Evaluate(float x)
    {
        if (x <= 0f) return 0f;
        if (x >= 1f) return 1f;
        if (MathF.Abs(X1 - Y1) < 1e-4f && MathF.Abs(X2 - Y2) < 1e-4f) return x;

        // Solve B_x(t) = x using Newton-Raphson + bisection fallback
        float t = x;
        for (int i = 0; i < 8; i++)
        {
            float inv = 1f - t;
            float bx = 3f * inv * inv * t * X1 + 3f * inv * t * t * X2 + t * t * t;
            float err = bx - x;
            if (MathF.Abs(err) < 1e-5f) break;
            float dx = 3f * inv * inv * X1 + 6f * inv * t * (X2 - X1) + 3f * t * t * (1f - X2);
            if (MathF.Abs(dx) < 1e-6f) break;
            t = Math.Clamp(t - err / dx, 0f, 1f);
        }

        float invT = 1f - t;
        return 3f * invT * invT * t * Y1 + 3f * invT * t * t * Y2 + t * t * t;
    }
}

public readonly struct VmdBoneFrame
{
    public int Frame { get; init; }
    public Vector3 Position { get; init; }
    public Quaternion Rotation { get; init; }
    public VmdBezierCurve CurveX { get; init; }
    public VmdBezierCurve CurveY { get; init; }
    public VmdBezierCurve CurveZ { get; init; }
    public VmdBezierCurve CurveR { get; init; }
}

public readonly struct VmdMorphFrame
{
    public int Frame { get; init; }
    public float Weight { get; init; }
}

public static class VmdReader
{
    private static readonly Encoding ShiftJis;

    static VmdReader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        ShiftJis = Encoding.GetEncoding(932);
    }

    public static VmdMotion ReadFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadStream(fs);
    }

    public static VmdMotion ReadStream(Stream stream)
    {
        using var br = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

        byte[] headerBytes = br.ReadBytes(30);
        if (headerBytes.Length < 30)
            throw new InvalidDataException("无效的 VMD 文件头。");

        string sig = Encoding.ASCII.GetString(headerBytes).TrimEnd('\0');
        int modelNameLen = sig.StartsWith("Vocaloid Motion Data 0002", StringComparison.Ordinal) ? 20 : 10;
        if (!sig.StartsWith("Vocaloid Motion Data", StringComparison.Ordinal))
            throw new InvalidDataException($"不支持的 VMD 签名: {sig}");

        var motion = new VmdMotion
        {
            ModelName = ReadFixedShiftJis(br.ReadBytes(modelNameLen))
        };

        int maxFrame = 0;

        // 1. Bone frames
        if (stream.Position + 4 <= stream.Length)
        {
            uint boneFrameCount = br.ReadUInt32();
            for (uint i = 0; i < boneFrameCount; i++)
            {
                string boneName = ReadFixedShiftJis(br.ReadBytes(15));
                int frame = (int)br.ReadUInt32();
                var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var rot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                if (rot.LengthSquared() < 1e-8f) rot = Quaternion.Identity;
                else rot = Quaternion.Normalize(rot);

                byte[] interp = br.ReadBytes(64);
                var kf = new VmdBoneFrame
                {
                    Frame = frame,
                    Position = pos,
                    Rotation = rot,
                    CurveX = new VmdBezierCurve(interp[0], interp[4], interp[8], interp[12]),
                    CurveY = new VmdBezierCurve(interp[1], interp[5], interp[9], interp[13]),
                    CurveZ = new VmdBezierCurve(interp[2], interp[6], interp[10], interp[14]),
                    CurveR = new VmdBezierCurve(interp[3], interp[7], interp[11], interp[15])
                };

                if (!motion.BoneTracks.TryGetValue(boneName, out var list))
                {
                    list = [];
                    motion.BoneTracks[boneName] = list;
                }
                list.Add(kf);
                if (frame > maxFrame) maxFrame = frame;
            }
        }

        // 2. Morph frames
        if (stream.Position + 4 <= stream.Length)
        {
            uint morphFrameCount = br.ReadUInt32();
            for (uint i = 0; i < morphFrameCount; i++)
            {
                string morphName = ReadFixedShiftJis(br.ReadBytes(15));
                int frame = (int)br.ReadUInt32();
                float weight = br.ReadSingle();

                if (!motion.MorphTracks.TryGetValue(morphName, out var list))
                {
                    list = [];
                    motion.MorphTracks[morphName] = list;
                }
                list.Add(new VmdMorphFrame { Frame = frame, Weight = weight });
                if (frame > maxFrame) maxFrame = frame;
            }
        }

        // Sort tracks by frame number
        foreach (var list in motion.BoneTracks.Values)
            list.Sort((a, b) => a.Frame.CompareTo(b.Frame));
        foreach (var list in motion.MorphTracks.Values)
            list.Sort((a, b) => a.Frame.CompareTo(b.Frame));

        motion.MaxFrame = maxFrame;
        return motion;
    }

    private static string ReadFixedShiftJis(byte[] bytes)
    {
        int zero = Array.IndexOf(bytes, (byte)0);
        int len = zero >= 0 ? zero : bytes.Length;
        return len == 0 ? string.Empty : ShiftJis.GetString(bytes, 0, len);
    }
}
