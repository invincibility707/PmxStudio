using System.Numerics;
using PmxStudio.Core.Models;

namespace PmxStudio.Animation.Physics;

/// <summary>
/// Pure C# SIMD XPBD RigidBody & 6DoF Spring Constraint solver tailored 1:1 for PMX/MMD models.
/// Zero native DLL dependencies, 120Hz substepping, and velocity/compliance clamping to prevent skirt/hair explosions.
/// </summary>
public sealed class PmxPhysicsWorld
{
    private const float FixedSubStep = 1f / 120f;
    private const int MaxSubStepsPerFrame = 4;
    private const int ConstraintIterations = 4;
    private const float MaxLinearSpeed = 90f;
    private const float MaxAngularSpeed = 24f;

    private PmxDocument? _doc;
    private BodyState[] _bodies = [];
    private JointState[] _joints = [];
    private float _accumulator;

    public Vector3 Gravity { get; set; } = new(0f, -98f, 0f);
    public bool Enabled { get; set; } = true;
    public int BodyCount => _bodies.Length;
    public int JointCount => _joints.Length;

    private struct BodyState
    {
        public int BoneIndex;
        public PmxRigidBodyPhysicsMode Mode;
        public PmxRigidBodyShape Shape;
        public byte Group;
        public ushort CollisionMask;
        public Vector3 Size;
        public float InvMass;
        public float LinearDamping;
        public float AngularDamping;
        public float Friction;
        public float Restitution;
        public float BoundingRadius;

        // Bind-pose relative transforms between bone and rigid body
        public Matrix4x4 BoneToBody;
        public Matrix4x4 BodyToBone;

        // Dynamic world state
        public Vector3 Position;
        public Quaternion Rotation;
        public Vector3 PrevPosition;
        public Quaternion PrevRotation;
        public Vector3 LinearVelocity;
        public Vector3 AngularVelocity;
    }

    private struct JointState
    {
        public int BodyA;
        public int BodyB;
        public Vector3 LocalPosA;
        public Quaternion LocalRotA;
        public Vector3 LocalPosB;
        public Quaternion LocalRotB;
        public Vector3 LinearLower;
        public Vector3 LinearUpper;
        public Vector3 AngularLower;
        public Vector3 AngularUpper;
        public Vector3 LinearSpring;
        public Vector3 AngularSpring;
    }

    public void Build(PmxDocument doc, Matrix4x4[] restBoneWorld)
    {
        _doc = doc;
        _accumulator = 0f;
        int rbCount = doc.RigidBodies.Count;
        _bodies = new BodyState[rbCount];

        for (int i = 0; i < rbCount; i++)
        {
            var rb = doc.RigidBodies[i];
            Matrix4x4 rbWorld = MmdMath.CreateEulerZxy(rb.Rotation) * Matrix4x4.CreateTranslation(rb.Position);
            Matrix4x4 boneWorld = (uint)rb.BoneIndex < (uint)restBoneWorld.Length
                ? restBoneWorld[rb.BoneIndex]
                : Matrix4x4.Identity;

            Matrix4x4.Invert(boneWorld, out Matrix4x4 invBone);
            Matrix4x4.Invert(rbWorld, out Matrix4x4 invRb);

            float radius = rb.Shape switch
            {
                PmxRigidBodyShape.Sphere => MathF.Max(0.05f, rb.Size.X),
                PmxRigidBodyShape.Box => MathF.Max(0.05f, rb.Size.Length()),
                PmxRigidBodyShape.Capsule => MathF.Max(0.05f, rb.Size.X + rb.Size.Y * 0.5f),
                _ => 0.5f
            };

            bool isDynamic = rb.PhysicsMode != PmxRigidBodyPhysicsMode.FollowBone && rb.Mass > 1e-5f;
            Quaternion rot = MmdMath.SafeNormalize(Quaternion.CreateFromRotationMatrix(rbWorld));

            _bodies[i] = new BodyState
            {
                BoneIndex = rb.BoneIndex,
                Mode = rb.PhysicsMode,
                Shape = rb.Shape,
                Group = rb.Group,
                CollisionMask = rb.CollisionMask,
                Size = new Vector3(
                    MathF.Max(0.02f, rb.Size.X),
                    MathF.Max(0.02f, rb.Size.Y),
                    MathF.Max(0.02f, rb.Size.Z)),
                InvMass = isDynamic ? 1f / MathF.Max(0.05f, rb.Mass) : 0f,
                LinearDamping = Math.Clamp(rb.LinearDamping, 0f, 0.999f),
                AngularDamping = Math.Clamp(rb.AngularDamping, 0f, 0.999f),
                Friction = Math.Clamp(rb.Friction, 0f, 2f),
                Restitution = Math.Clamp(rb.Restitution, 0f, 1f),
                BoundingRadius = radius,
                BoneToBody = rbWorld * invBone,
                BodyToBone = boneWorld * invRb,
                Position = rb.Position,
                Rotation = rot,
                PrevPosition = rb.Position,
                PrevRotation = rot,
                LinearVelocity = Vector3.Zero,
                AngularVelocity = Vector3.Zero
            };
        }

        var validJoints = new List<JointState>(doc.Joints.Count);
        foreach (var j in doc.Joints)
        {
            if ((uint)j.RigidBodyA >= (uint)rbCount || (uint)j.RigidBodyB >= (uint)rbCount)
                continue;
            if (j.RigidBodyA == j.RigidBodyB)
                continue;

            ref readonly var bA = ref _bodies[j.RigidBodyA];
            ref readonly var bB = ref _bodies[j.RigidBodyB];

            Quaternion jRot = MmdMath.CreateQuaternionFromEulerZxy(j.Rotation);
            Quaternion invA = Quaternion.Conjugate(bA.Rotation);
            Quaternion invB = Quaternion.Conjugate(bB.Rotation);

            validJoints.Add(new JointState
            {
                BodyA = j.RigidBodyA,
                BodyB = j.RigidBodyB,
                LocalPosA = Vector3.Transform(j.Position - bA.Position, invA),
                LocalRotA = MmdMath.SafeNormalize(invA * jRot),
                LocalPosB = Vector3.Transform(j.Position - bB.Position, invB),
                LocalRotB = MmdMath.SafeNormalize(invB * jRot),
                LinearLower = Vector3.Min(j.LinearLowerLimit, j.LinearUpperLimit),
                LinearUpper = Vector3.Max(j.LinearLowerLimit, j.LinearUpperLimit),
                AngularLower = Vector3.Min(j.AngularLowerLimit, j.AngularUpperLimit),
                AngularUpper = Vector3.Max(j.AngularLowerLimit, j.AngularUpperLimit),
                LinearSpring = j.LinearSpring,
                AngularSpring = j.AngularSpring
            });
        }

        _joints = [.. validJoints];
    }

    public void ResetToBones(Matrix4x4[] boneWorldMatrices)
    {
        _accumulator = 0f;
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref var b = ref _bodies[i];
            if ((uint)b.BoneIndex < (uint)boneWorldMatrices.Length)
            {
                Matrix4x4 m = b.BoneToBody * boneWorldMatrices[b.BoneIndex];
                b.Position = m.Translation;
                b.Rotation = MmdMath.SafeNormalize(Quaternion.CreateFromRotationMatrix(m));
            }
            b.PrevPosition = b.Position;
            b.PrevRotation = b.Rotation;
            b.LinearVelocity = Vector3.Zero;
            b.AngularVelocity = Vector3.Zero;
        }
    }

    public void Step(float deltaSeconds, Matrix4x4[] boneWorldMatrices)
    {
        if (!Enabled || _doc == null || _bodies.Length == 0 || deltaSeconds <= 0f)
            return;

        _accumulator = MathF.Min(_accumulator + deltaSeconds, FixedSubStep * MaxSubStepsPerFrame);
        int steps = 0;
        while (_accumulator >= FixedSubStep && steps < MaxSubStepsPerFrame)
        {
            SimulateSubStep(FixedSubStep, boneWorldMatrices);
            _accumulator -= FixedSubStep;
            steps++;
        }

        // Write simulated dynamic rigid body transforms back to bones
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref readonly var b = ref _bodies[i];
            if (b.Mode == PmxRigidBodyPhysicsMode.FollowBone) continue;
            if ((uint)b.BoneIndex >= (uint)boneWorldMatrices.Length) continue;

            Matrix4x4 bodyWorld = Matrix4x4.CreateFromQuaternion(b.Rotation) * Matrix4x4.CreateTranslation(b.Position);
            Matrix4x4 boneWorld = b.BodyToBone * bodyWorld;

            if (b.Mode == PmxRigidBodyPhysicsMode.DynamicWithBonePosition)
            {
                // Preserve animated bone translation, keep simulated rotation
                Vector3 animPos = boneWorldMatrices[b.BoneIndex].Translation;
                boneWorld.M41 = animPos.X;
                boneWorld.M42 = animPos.Y;
                boneWorld.M43 = animPos.Z;
            }

            boneWorldMatrices[b.BoneIndex] = boneWorld;
        }
    }

    public bool TryGetBodyTransform(int bodyIndex, out Vector3 position, out Quaternion rotation)
    {
        if ((uint)bodyIndex < (uint)_bodies.Length)
        {
            position = _bodies[bodyIndex].Position;
            rotation = _bodies[bodyIndex].Rotation;
            return true;
        }
        position = Vector3.Zero;
        rotation = Quaternion.Identity;
        return false;
    }

    private void SimulateSubStep(float dt, Matrix4x4[] boneWorldMatrices)
    {
        // 1. Sync kinematic bodies & predict dynamic bodies
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref var b = ref _bodies[i];
            b.PrevPosition = b.Position;
            b.PrevRotation = b.Rotation;

            if (b.Mode == PmxRigidBodyPhysicsMode.FollowBone || b.InvMass <= 0f)
            {
                if ((uint)b.BoneIndex < (uint)boneWorldMatrices.Length)
                {
                    Matrix4x4 target = b.BoneToBody * boneWorldMatrices[b.BoneIndex];
                    b.Position = target.Translation;
                    b.Rotation = MmdMath.SafeNormalize(Quaternion.CreateFromRotationMatrix(target));
                    b.LinearVelocity = (b.Position - b.PrevPosition) / dt;
                }
                continue;
            }

            // Exponential damping matching Bullet's per-second damping factor
            float linDamp = MathF.Pow(1f - b.LinearDamping, dt);
            float angDamp = MathF.Pow(1f - b.AngularDamping, dt);

            b.LinearVelocity = (b.LinearVelocity + Gravity * dt) * linDamp;
            b.AngularVelocity *= angDamp;

            // Clamp velocity to guarantee explosion-proof behavior
            float linSpeed = b.LinearVelocity.Length();
            if (linSpeed > MaxLinearSpeed)
                b.LinearVelocity *= MaxLinearSpeed / linSpeed;

            float angSpeed = b.AngularVelocity.Length();
            if (angSpeed > MaxAngularSpeed)
                b.AngularVelocity *= MaxAngularSpeed / angSpeed;

            b.Position += b.LinearVelocity * dt;

            if (angSpeed > 1e-6f)
            {
                Quaternion dq = Quaternion.CreateFromAxisAngle(b.AngularVelocity / angSpeed, angSpeed * dt);
                b.Rotation = MmdMath.SafeNormalize(dq * b.Rotation);
            }
        }

        // 2. Iterative XPBD 6DoF Joint & Collision Solver
        for (int iter = 0; iter < ConstraintIterations; iter++)
        {
            SolveJoints(dt);
            SolveCollisions();
            EnforceType2BoneAlignment(boneWorldMatrices);
        }

        // 3. Derive updated velocities from XPBD position/rotation delta
        float invDt = 1f / dt;
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref var b = ref _bodies[i];
            if (b.InvMass <= 0f) continue;

            b.LinearVelocity = (b.Position - b.PrevPosition) * invDt;
            float linSpeed = b.LinearVelocity.Length();
            if (linSpeed > MaxLinearSpeed)
                b.LinearVelocity *= MaxLinearSpeed / linSpeed;

            Quaternion deltaQ = b.Rotation * Quaternion.Conjugate(b.PrevRotation);
            if (deltaQ.W < 0f)
                deltaQ = new Quaternion(-deltaQ.X, -deltaQ.Y, -deltaQ.Z, -deltaQ.W);

            Vector3 axis = new(deltaQ.X, deltaQ.Y, deltaQ.Z);
            float sinHalf = axis.Length();
            if (sinHalf > 1e-6f)
            {
                float angle = 2f * MathF.Atan2(sinHalf, Math.Clamp(deltaQ.W, -1f, 1f));
                b.AngularVelocity = (axis / sinHalf) * (angle * invDt);
            }
            else
            {
                b.AngularVelocity = Vector3.Zero;
            }
        }
    }

    private void SolveJoints(float dt)
    {
        for (int i = 0; i < _joints.Length; i++)
        {
            ref readonly var j = ref _joints[i];
            ref var a = ref _bodies[j.BodyA];
            ref var b = ref _bodies[j.BodyB];

            float wA = a.InvMass;
            float wB = b.InvMass;
            float wSum = wA + wB;
            if (wSum <= 0f) continue;

            Quaternion frameA = MmdMath.SafeNormalize(a.Rotation * j.LocalRotA);
            Quaternion frameB = MmdMath.SafeNormalize(b.Rotation * j.LocalRotB);
            Vector3 anchorA = a.Position + Vector3.Transform(j.LocalPosA, a.Rotation);
            Vector3 anchorB = b.Position + Vector3.Transform(j.LocalPosB, b.Rotation);

            // Linear constraint in Joint Frame A
            Quaternion invFrameA = Quaternion.Conjugate(frameA);
            Vector3 relPosLocal = Vector3.Transform(anchorB - anchorA, invFrameA);

            // Spring attraction towards 0 + hard clamp to [LinearLower, LinearUpper]
            Vector3 targetLocal = relPosLocal;
            if (j.LinearSpring.X > 0f) targetLocal.X *= 1f / (1f + j.LinearSpring.X * dt * dt);
            if (j.LinearSpring.Y > 0f) targetLocal.Y *= 1f / (1f + j.LinearSpring.Y * dt * dt);
            if (j.LinearSpring.Z > 0f) targetLocal.Z *= 1f / (1f + j.LinearSpring.Z * dt * dt);

            targetLocal = Vector3.Clamp(targetLocal, j.LinearLower, j.LinearUpper);
            Vector3 corrLocal = targetLocal - relPosLocal;

            if (corrLocal.LengthSquared() > 1e-10f)
            {
                Vector3 corrWorld = Vector3.Transform(corrLocal, frameA);
                float ratioA = wA / wSum;
                float ratioB = wB / wSum;
                a.Position -= corrWorld * ratioA;
                b.Position += corrWorld * ratioB;
            }

            // Angular constraint in Joint Frame A
            Quaternion qRel = MmdMath.SafeNormalize(invFrameA * frameB);
            Vector3 euler = MmdMath.ExtractEulerZxy(qRel);
            Vector3 targetEuler = euler;
            if (j.AngularSpring.X > 0f) targetEuler.X *= 1f / (1f + j.AngularSpring.X * dt * dt);
            if (j.AngularSpring.Y > 0f) targetEuler.Y *= 1f / (1f + j.AngularSpring.Y * dt * dt);
            if (j.AngularSpring.Z > 0f) targetEuler.Z *= 1f / (1f + j.AngularSpring.Z * dt * dt);

            targetEuler = Vector3.Clamp(targetEuler, j.AngularLower, j.AngularUpper);
            if ((targetEuler - euler).LengthSquared() > 1e-8f)
            {
                Quaternion qTargetRel = MmdMath.CreateQuaternionFromEulerZxy(targetEuler);
                Quaternion qDesiredB = MmdMath.SafeNormalize(frameA * qTargetRel * Quaternion.Conjugate(j.LocalRotB));

                float ratioA = wA / wSum;
                float ratioB = wB / wSum;
                if (wB > 0f)
                    b.Rotation = MmdMath.ShortestSlerp(b.Rotation, qDesiredB, ratioB * 0.65f);
                if (wA > 0f)
                {
                    Quaternion qDesiredA = MmdMath.SafeNormalize(frameB * Quaternion.Conjugate(qTargetRel) * Quaternion.Conjugate(j.LocalRotA));
                    a.Rotation = MmdMath.ShortestSlerp(a.Rotation, qDesiredA, ratioA * 0.65f);
                }
            }
        }
    }

    private void SolveCollisions()
    {
        int n = _bodies.Length;
        for (int i = 0; i < n; i++)
        {
            ref var a = ref _bodies[i];
            for (int j = i + 1; j < n; j++)
            {
                ref var b = ref _bodies[j];
                if (a.InvMass <= 0f && b.InvMass <= 0f) continue;

                // PMX 16-bit collision group mask filter
                bool aHitsB = (a.CollisionMask & (1 << b.Group)) != 0;
                bool bHitsA = (b.CollisionMask & (1 << a.Group)) != 0;
                if (!aHitsB || !bHitsA) continue;

                // Broad-phase bounding sphere test
                float maxDist = a.BoundingRadius + b.BoundingRadius;
                Vector3 d = b.Position - a.Position;
                if (d.LengthSquared() >= maxDist * maxDist) continue;

                if (ComputePenetration(in a, in b, out Vector3 normal, out float depth) && depth > 1e-5f)
                {
                    float wSum = a.InvMass + b.InvMass;
                    if (wSum <= 0f) continue;
                    Vector3 push = normal * (depth * 0.8f);
                    a.Position -= push * (a.InvMass / wSum);
                    b.Position += push * (b.InvMass / wSum);
                }
            }
        }
    }

    private void EnforceType2BoneAlignment(Matrix4x4[] boneWorldMatrices)
    {
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref var b = ref _bodies[i];
            if (b.Mode != PmxRigidBodyPhysicsMode.DynamicWithBonePosition) continue;
            if ((uint)b.BoneIndex >= (uint)boneWorldMatrices.Length) continue;

            // Keep simulated rotation, snap bone anchor back to animated bone position
            Vector3 animBonePos = boneWorldMatrices[b.BoneIndex].Translation;
            Vector3 boneToBodyOffset = Vector3.Transform(b.BoneToBody.Translation, b.Rotation);
            b.Position = animBonePos + boneToBodyOffset;
        }
    }

    private static bool ComputePenetration(in BodyState a, in BodyState b, out Vector3 normalFromAToB, out float depth)
    {
        // Fast analytical primitive overlap using closest-point projection (accurate for Sphere/Capsule/Box MMD bodies)
        Vector3 closestOnA = ClosestPointOnShape(in a, b.Position);
        Vector3 closestOnB = ClosestPointOnShape(in b, closestOnA);
        closestOnA = ClosestPointOnShape(in a, closestOnB);

        float radA = a.Shape == PmxRigidBodyShape.Box ? 0f : a.Size.X;
        float radB = b.Shape == PmxRigidBodyShape.Box ? 0f : b.Size.X;

        Vector3 diff = closestOnB - closestOnA;
        float distSq = diff.LengthSquared();
        float minDist = radA + radB;

        if (minDist > 0f)
        {
            if (distSq >= minDist * minDist)
            {
                normalFromAToB = Vector3.UnitY;
                depth = 0f;
                return false;
            }
            float dist = MathF.Sqrt(distSq);
            normalFromAToB = dist > 1e-6f
                ? diff / dist
                : MmdMath.SafeNormalize(b.Position - a.Position, Vector3.UnitY);
            depth = minDist - dist;
            return true;
        }

        // Box vs Box fallback via bounding-box center separation
        Vector3 centerDiff = b.Position - a.Position;
        float approxDist = centerDiff.Length();
        float approxSum = (a.Size.X + a.Size.Y + a.Size.Z + b.Size.X + b.Size.Y + b.Size.Z) / 3f;
        if (approxDist < approxSum)
        {
            normalFromAToB = MmdMath.SafeNormalize(centerDiff, Vector3.UnitY);
            depth = (approxSum - approxDist) * 0.5f;
            return true;
        }

        normalFromAToB = Vector3.UnitY;
        depth = 0f;
        return false;
    }

    private static Vector3 ClosestPointOnShape(in BodyState body, Vector3 worldPoint)
    {
        if (body.Shape == PmxRigidBodyShape.Sphere)
            return body.Position; // Radius handled in caller

        Quaternion invRot = Quaternion.Conjugate(body.Rotation);
        Vector3 local = Vector3.Transform(worldPoint - body.Position, invRot);

        if (body.Shape == PmxRigidBodyShape.Capsule)
        {
            float halfH = body.Size.Y * 0.5f;
            local = new Vector3(0f, Math.Clamp(local.Y, -halfH, halfH), 0f);
            return body.Position + Vector3.Transform(local, body.Rotation);
        }

        // Box (Size in PMX is half-extents!)
        Vector3 clamped = Vector3.Clamp(local, -body.Size, body.Size);
        return body.Position + Vector3.Transform(clamped, body.Rotation);
    }
}
