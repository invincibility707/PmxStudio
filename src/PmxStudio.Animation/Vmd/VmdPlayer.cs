using System.Numerics;
using PmxStudio.Core.IO;
using PmxStudio.Core.Models;

namespace PmxStudio.Animation.Vmd;

public sealed class VmdPlayer
{
    public const float StandardFps = 30f;

    private readonly List<(int BoneIndex, List<VmdBoneFrame> Frames)> _boundBones = [];
    private readonly List<(int MorphIndex, List<VmdMorphFrame> Frames)> _boundMorphs = [];

    public VmdMotion? Motion { get; private set; }
    public float CurrentFrame { get; set; }
    public int MaxFrame => Motion?.MaxFrame ?? 0;
    public float PlaybackSpeed { get; set; } = 1f;
    public bool IsPlaying { get; set; }
    public bool IsLooping { get; set; } = true;
    public int MatchedBoneTrackCount => _boundBones.Count;
    public int MatchedMorphTrackCount => _boundMorphs.Count;

    public void Bind(PmxDocument doc, VmdMotion? motion)
    {
        Motion = motion;
        _boundBones.Clear();
        _boundMorphs.Clear();
        CurrentFrame = 0f;
        IsPlaying = false;

        if (motion == null) return;

        var boneLookup = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < doc.Bones.Count; i++)
            boneLookup.TryAdd(doc.Bones[i].Name, i);

        foreach (var (name, frames) in motion.BoneTracks)
        {
            if (frames.Count > 0 && boneLookup.TryGetValue(name, out int idx))
                _boundBones.Add((idx, frames));
        }

        var morphLookup = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < doc.Morphs.Count; i++)
            morphLookup.TryAdd(doc.Morphs[i].Name, i);

        foreach (var (name, frames) in motion.MorphTracks)
        {
            if (frames.Count > 0 && morphLookup.TryGetValue(name, out int idx))
                _boundMorphs.Add((idx, frames));
        }
    }

    public void Advance(float deltaSeconds)
    {
        if (!IsPlaying || Motion == null || MaxFrame <= 0) return;

        CurrentFrame += deltaSeconds * StandardFps * PlaybackSpeed;
        if (CurrentFrame > MaxFrame)
        {
            if (IsLooping)
                CurrentFrame %= MathF.Max(1f, MaxFrame);
            else
            {
                CurrentFrame = MaxFrame;
                IsPlaying = false;
            }
        }
        else if (CurrentFrame < 0f)
        {
            CurrentFrame = IsLooping ? MaxFrame : 0f;
        }
    }

    public void StepFrame(int deltaFrames)
    {
        if (Motion == null) return;
        CurrentFrame = Math.Clamp(MathF.Round(CurrentFrame) + deltaFrames, 0f, Math.Max(0, MaxFrame));
    }

    public void Sample(
        Vector3[] boneTranslations,
        Quaternion[] boneRotations,
        Action<int, float> setMorphWeight)
    {
        if (Motion == null) return;

        float f = CurrentFrame;

        foreach (var (boneIndex, frames) in _boundBones)
        {
            if ((uint)boneIndex >= (uint)boneTranslations.Length) continue;
            SampleBoneTrack(frames, f, out Vector3 pos, out Quaternion rot);
            boneTranslations[boneIndex] = pos;
            boneRotations[boneIndex] = rot;
        }

        foreach (var (morphIndex, frames) in _boundMorphs)
        {
            float w = SampleMorphTrack(frames, f);
            setMorphWeight(morphIndex, w);
        }
    }

    private static void SampleBoneTrack(List<VmdBoneFrame> frames, float frame, out Vector3 pos, out Quaternion rot)
    {
        if (frame <= frames[0].Frame || frames.Count == 1)
        {
            pos = frames[0].Position;
            rot = frames[0].Rotation;
            return;
        }

        int last = frames.Count - 1;
        if (frame >= frames[last].Frame)
        {
            pos = frames[last].Position;
            rot = frames[last].Rotation;
            return;
        }

        int lo = 0, hi = last;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (frames[mid].Frame <= frame) lo = mid;
            else hi = mid;
        }

        var a = frames[lo];
        var b = frames[hi];
        float span = MathF.Max(1e-5f, b.Frame - a.Frame);
        float t = Math.Clamp((frame - a.Frame) / span, 0f, 1f);

        float tx = b.CurveX.Evaluate(t);
        float ty = b.CurveY.Evaluate(t);
        float tz = b.CurveZ.Evaluate(t);
        float tr = b.CurveR.Evaluate(t);

        pos = new Vector3(
            a.Position.X + (b.Position.X - a.Position.X) * tx,
            a.Position.Y + (b.Position.Y - a.Position.Y) * ty,
            a.Position.Z + (b.Position.Z - a.Position.Z) * tz);
        rot = MmdMath.ShortestSlerp(a.Rotation, b.Rotation, tr);
    }

    private static float SampleMorphTrack(List<VmdMorphFrame> frames, float frame)
    {
        if (frame <= frames[0].Frame || frames.Count == 1)
            return frames[0].Weight;

        int last = frames.Count - 1;
        if (frame >= frames[last].Frame)
            return frames[last].Weight;

        int lo = 0, hi = last;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (frames[mid].Frame <= frame) lo = mid;
            else hi = mid;
        }

        var a = frames[lo];
        var b = frames[hi];
        float t = (frame - a.Frame) / MathF.Max(1e-5f, b.Frame - a.Frame);
        return a.Weight + (b.Weight - a.Weight) * t;
    }
}
