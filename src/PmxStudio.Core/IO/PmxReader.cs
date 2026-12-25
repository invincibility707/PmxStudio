using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using PmxStudio.Core.Models;

namespace PmxStudio.Core.IO;

public static class PmxReader
{
    public static PmxDocument ReadFile(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        var doc = ReadBytes(data);
        doc.FilePath = Path.GetFullPath(path);
        doc.IsDirty = false;
        return doc;
    }

    public static PmxDocument ReadStream(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ReadBytes(ms.ToArray());
    }

    public static PmxDocument ReadBytes(ReadOnlySpan<byte> data)
    {
        var reader = new SpanReader(data);

        // Signature: "PMX "
        if (data.Length < 12 ||
            data[0] != (byte)'P' || data[1] != (byte)'M' ||
            data[2] != (byte)'X' || data[3] != (byte)' ')
        {
            throw new InvalidDataException("无效的 PMX 文件头（预期签名 'PMX '）。");
        }
        reader.Skip(4);

        var header = new PmxHeader
        {
            Version = reader.ReadSingle()
        };

        byte globalsCount = reader.ReadByte();
        if (globalsCount < 8)
            throw new InvalidDataException($"PMX Globals 长度不足: {globalsCount}");

        header.Encoding = (PmxTextEncoding)reader.ReadByte();
        header.AdditionalVec4Count = reader.ReadByte();
        header.VertexIndexSize = reader.ReadByte();
        header.TextureIndexSize = reader.ReadByte();
        header.MaterialIndexSize = reader.ReadByte();
        header.BoneIndexSize = reader.ReadByte();
        header.MorphIndexSize = reader.ReadByte();
        header.RigidBodyIndexSize = reader.ReadByte();
        if (globalsCount > 8)
            reader.Skip(globalsCount - 8);

        Encoding textEncoding = header.Encoding == PmxTextEncoding.Utf8 ? Encoding.UTF8 : Encoding.Unicode;

        var doc = new PmxDocument
        {
            Header = header,
            Info = new PmxModelInfo
            {
                Name = reader.ReadText(textEncoding),
                NameEnglish = reader.ReadText(textEncoding),
                Comment = reader.ReadText(textEncoding),
                CommentEnglish = reader.ReadText(textEncoding)
            }
        };

        // 1. Vertices
        int vertexCount = reader.ReadInt32();
        var vertices = new PmxVertex[vertexCount];
        int addUvCount = header.AdditionalVec4Count;
        byte boneIdxSize = header.BoneIndexSize;

        for (int i = 0; i < vertexCount; i++)
        {
            ref PmxVertex v = ref vertices[i];
            v.Position = reader.ReadVector3();
            v.Normal = reader.ReadVector3();
            v.Uv = reader.ReadVector2();

            if (addUvCount >= 1) v.AddUv0 = reader.ReadVector4();
            if (addUvCount >= 2) v.AddUv1 = reader.ReadVector4();
            if (addUvCount >= 3) v.AddUv2 = reader.ReadVector4();
            if (addUvCount >= 4) v.AddUv3 = reader.ReadVector4();
            for (int u = 4; u < addUvCount; u++) reader.ReadVector4();

            v.WeightType = (PmxWeightType)reader.ReadByte();
            v.Bone0 = v.Bone1 = v.Bone2 = v.Bone3 = -1;

            switch (v.WeightType)
            {
                case PmxWeightType.Bdef1:
                    v.Bone0 = reader.ReadSignedIndex(boneIdxSize);
                    v.Weight0 = 1f;
                    break;
                case PmxWeightType.Bdef2:
                    v.Bone0 = reader.ReadSignedIndex(boneIdxSize);
                    v.Bone1 = reader.ReadSignedIndex(boneIdxSize);
                    v.Weight0 = reader.ReadSingle();
                    v.Weight1 = 1f - v.Weight0;
                    break;
                case PmxWeightType.Bdef4:
                case PmxWeightType.Qdef:
                    v.Bone0 = reader.ReadSignedIndex(boneIdxSize);
                    v.Bone1 = reader.ReadSignedIndex(boneIdxSize);
                    v.Bone2 = reader.ReadSignedIndex(boneIdxSize);
                    v.Bone3 = reader.ReadSignedIndex(boneIdxSize);
                    v.Weight0 = reader.ReadSingle();
                    v.Weight1 = reader.ReadSingle();
                    v.Weight2 = reader.ReadSingle();
                    v.Weight3 = reader.ReadSingle();
                    break;
                case PmxWeightType.Sdef:
                    v.Bone0 = reader.ReadSignedIndex(boneIdxSize);
                    v.Bone1 = reader.ReadSignedIndex(boneIdxSize);
                    v.Weight0 = reader.ReadSingle();
                    v.Weight1 = 1f - v.Weight0;
                    v.SdefC = reader.ReadVector3();
                    v.SdefR0 = reader.ReadVector3();
                    v.SdefR1 = reader.ReadVector3();
                    break;
                default:
                    throw new InvalidDataException($"未知的顶点权重类型: {(byte)v.WeightType} (顶点 #{i})");
            }

            v.EdgeScale = reader.ReadSingle();
        }
        doc.Vertices = vertices;

        // 2. Surfaces (vertex indices: unsigned for 1/2 bytes, signed for 4 bytes)
        int indexCount = reader.ReadInt32();
        var indices = new int[indexCount];
        byte vtxIdxSize = header.VertexIndexSize;
        if (vtxIdxSize == 2)
        {
            for (int i = 0; i < indexCount; i++)
                indices[i] = reader.ReadUInt16();
        }
        else if (vtxIdxSize == 4)
        {
            for (int i = 0; i < indexCount; i++)
                indices[i] = reader.ReadInt32();
        }
        else
        {
            for (int i = 0; i < indexCount; i++)
                indices[i] = reader.ReadByte();
        }
        doc.Indices = indices;

        // 3. Textures
        int texCount = reader.ReadInt32();
        doc.Textures = new List<string>(texCount);
        for (int i = 0; i < texCount; i++)
            doc.Textures.Add(reader.ReadText(textEncoding));

        // 4. Materials
        int matCount = reader.ReadInt32();
        doc.Materials = new List<PmxMaterial>(matCount);
        for (int i = 0; i < matCount; i++)
        {
            var m = new PmxMaterial
            {
                Name = reader.ReadText(textEncoding),
                NameEnglish = reader.ReadText(textEncoding),
                Diffuse = reader.ReadVector4(),
                Specular = reader.ReadVector3(),
                SpecularPower = reader.ReadSingle(),
                Ambient = reader.ReadVector3(),
                DrawFlags = (PmxMaterialDrawFlags)reader.ReadByte(),
                EdgeColor = reader.ReadVector4(),
                EdgeSize = reader.ReadSingle(),
                TextureIndex = reader.ReadSignedIndex(header.TextureIndexSize),
                SphereTextureIndex = reader.ReadSignedIndex(header.TextureIndexSize),
                SphereMode = (PmxSphereMode)reader.ReadByte(),
                SharedToonFlag = reader.ReadByte() != 0
            };
            m.ToonIndex = m.SharedToonFlag
                ? reader.ReadByte()
                : reader.ReadSignedIndex(header.TextureIndexSize);
            m.Memo = reader.ReadText(textEncoding);
            m.FaceVertexCount = reader.ReadInt32();
            doc.Materials.Add(m);
        }

        // 5. Bones
        int boneCount = reader.ReadInt32();
        doc.Bones = new List<PmxBone>(boneCount);
        for (int i = 0; i < boneCount; i++)
        {
            var b = new PmxBone
            {
                Name = reader.ReadText(textEncoding),
                NameEnglish = reader.ReadText(textEncoding),
                Position = reader.ReadVector3(),
                ParentBoneIndex = reader.ReadSignedIndex(boneIdxSize),
                DeformHierarchy = reader.ReadInt32(),
                Flags = (PmxBoneFlags)reader.ReadUInt16()
            };

            if ((b.Flags & PmxBoneFlags.ConnectionByBone) != 0)
                b.TailBoneIndex = reader.ReadSignedIndex(boneIdxSize);
            else
                b.TailPositionOffset = reader.ReadVector3();

            if ((b.Flags & (PmxBoneFlags.AppendRotation | PmxBoneFlags.AppendMove)) != 0)
            {
                b.AppendParentIndex = reader.ReadSignedIndex(boneIdxSize);
                b.AppendRatio = reader.ReadSingle();
            }

            if ((b.Flags & PmxBoneFlags.FixedAxis) != 0)
                b.FixedAxis = reader.ReadVector3();

            if ((b.Flags & PmxBoneFlags.LocalAxis) != 0)
            {
                b.LocalAxisX = reader.ReadVector3();
                b.LocalAxisZ = reader.ReadVector3();
            }

            if ((b.Flags & PmxBoneFlags.ExternalParent) != 0)
                b.ExternalParentKey = reader.ReadInt32();

            if ((b.Flags & PmxBoneFlags.Ik) != 0)
            {
                b.IkTargetBoneIndex = reader.ReadSignedIndex(boneIdxSize);
                b.IkLoopCount = reader.ReadInt32();
                b.IkLimitAngle = reader.ReadSingle();
                int linkCount = reader.ReadInt32();
                b.IkLinks = new List<PmxIkLink>(linkCount);
                for (int k = 0; k < linkCount; k++)
                {
                    var link = new PmxIkLink
                    {
                        BoneIndex = reader.ReadSignedIndex(boneIdxSize),
                        HasAngleLimit = reader.ReadByte() != 0
                    };
                    if (link.HasAngleLimit)
                    {
                        link.LowerLimit = reader.ReadVector3();
                        link.UpperLimit = reader.ReadVector3();
                    }
                    b.IkLinks.Add(link);
                }
            }

            doc.Bones.Add(b);
        }

        // 6. Morphs
        int morphCount = reader.ReadInt32();
        doc.Morphs = new List<PmxMorph>(morphCount);
        for (int i = 0; i < morphCount; i++)
        {
            var morph = new PmxMorph
            {
                Name = reader.ReadText(textEncoding),
                NameEnglish = reader.ReadText(textEncoding),
                Panel = (PmxMorphPanel)reader.ReadByte(),
                Type = (PmxMorphType)reader.ReadByte()
            };

            int offsetCount = reader.ReadInt32();
            switch (morph.Type)
            {
                case PmxMorphType.Group:
                case PmxMorphType.Flip:
                    morph.GroupOffsets = new List<PmxGroupMorphOffset>(offsetCount);
                    for (int j = 0; j < offsetCount; j++)
                    {
                        morph.GroupOffsets.Add(new PmxGroupMorphOffset
                        {
                            MorphIndex = reader.ReadSignedIndex(header.MorphIndexSize),
                            Weight = reader.ReadSingle()
                        });
                    }
                    break;

                case PmxMorphType.Vertex:
                    morph.VertexOffsets = new List<PmxVertexMorphOffset>(offsetCount);
                    for (int j = 0; j < offsetCount; j++)
                    {
                        morph.VertexOffsets.Add(new PmxVertexMorphOffset
                        {
                            VertexIndex = reader.ReadVertexIndex(vtxIdxSize),
                            Offset = reader.ReadVector3()
                        });
                    }
                    break;

                case PmxMorphType.Bone:
                    morph.BoneOffsets = new List<PmxBoneMorphOffset>(offsetCount);
                    for (int j = 0; j < offsetCount; j++)
                    {
                        morph.BoneOffsets.Add(new PmxBoneMorphOffset
                        {
                            BoneIndex = reader.ReadSignedIndex(boneIdxSize),
                            Translation = reader.ReadVector3(),
                            Rotation = reader.ReadQuaternion()
                        });
                    }
                    break;

                case PmxMorphType.Uv:
                case PmxMorphType.AdditionalUv1:
                case PmxMorphType.AdditionalUv2:
                case PmxMorphType.AdditionalUv3:
                case PmxMorphType.AdditionalUv4:
                    morph.UvOffsets = new List<PmxUvMorphOffset>(offsetCount);
                    for (int j = 0; j < offsetCount; j++)
                    {
                        morph.UvOffsets.Add(new PmxUvMorphOffset
                        {
                            VertexIndex = reader.ReadVertexIndex(vtxIdxSize),
                            Offset = reader.ReadVector4()
                        });
                    }
                    break;

                case PmxMorphType.Material:
                    morph.MaterialOffsets = new List<PmxMaterialMorphOffset>(offsetCount);
                    for (int j = 0; j < offsetCount; j++)
                    {
                        morph.MaterialOffsets.Add(new PmxMaterialMorphOffset
                        {
                            MaterialIndex = reader.ReadSignedIndex(header.MaterialIndexSize),
                            Operation = reader.ReadByte(),
                            Diffuse = reader.ReadVector4(),
                            Specular = reader.ReadVector3(),
                            SpecularPower = reader.ReadSingle(),
                            Ambient = reader.ReadVector3(),
                            EdgeColor = reader.ReadVector4(),
                            EdgeSize = reader.ReadSingle(),
                            TextureTint = reader.ReadVector4(),
                            SphereTint = reader.ReadVector4(),
                            ToonTint = reader.ReadVector4()
                        });
                    }
                    break;

                case PmxMorphType.Impulse:
                    morph.ImpulseOffsets = new List<PmxImpulseMorphOffset>(offsetCount);
                    for (int j = 0; j < offsetCount; j++)
                    {
                        morph.ImpulseOffsets.Add(new PmxImpulseMorphOffset
                        {
                            RigidBodyIndex = reader.ReadSignedIndex(header.RigidBodyIndexSize),
                            IsLocal = reader.ReadByte(),
                            Velocity = reader.ReadVector3(),
                            Torque = reader.ReadVector3()
                        });
                    }
                    break;

                default:
                    throw new InvalidDataException($"未知的 Morph 类型: {(byte)morph.Type}");
            }

            doc.Morphs.Add(morph);
        }

        // 7. Display Frames
        int frameCount = reader.ReadInt32();
        doc.DisplayFrames = new List<PmxDisplayFrame>(frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            var frame = new PmxDisplayFrame
            {
                Name = reader.ReadText(textEncoding),
                NameEnglish = reader.ReadText(textEncoding),
                IsSpecial = reader.ReadByte() != 0
            };
            int elemCount = reader.ReadInt32();
            frame.Elements = new List<PmxDisplayFrameElement>(elemCount);
            for (int j = 0; j < elemCount; j++)
            {
                bool isMorph = reader.ReadByte() != 0;
                int idx = isMorph
                    ? reader.ReadSignedIndex(header.MorphIndexSize)
                    : reader.ReadSignedIndex(boneIdxSize);
                frame.Elements.Add(new PmxDisplayFrameElement { IsMorph = isMorph, Index = idx });
            }
            doc.DisplayFrames.Add(frame);
        }

        // 8. Rigid Bodies
        int rbCount = reader.ReadInt32();
        doc.RigidBodies = new List<PmxRigidBody>(rbCount);
        for (int i = 0; i < rbCount; i++)
        {
            doc.RigidBodies.Add(new PmxRigidBody
            {
                Name = reader.ReadText(textEncoding),
                NameEnglish = reader.ReadText(textEncoding),
                BoneIndex = reader.ReadSignedIndex(boneIdxSize),
                Group = reader.ReadByte(),
                CollisionMask = reader.ReadUInt16(),
                Shape = (PmxRigidBodyShape)reader.ReadByte(),
                Size = reader.ReadVector3(),
                Position = reader.ReadVector3(),
                Rotation = reader.ReadVector3(),
                Mass = reader.ReadSingle(),
                LinearDamping = reader.ReadSingle(),
                AngularDamping = reader.ReadSingle(),
                Restitution = reader.ReadSingle(),
                Friction = reader.ReadSingle(),
                PhysicsMode = (PmxRigidBodyPhysicsMode)reader.ReadByte()
            });
        }

        // 9. Joints
        int jointCount = reader.ReadInt32();
        doc.Joints = new List<PmxJoint>(jointCount);
        for (int i = 0; i < jointCount; i++)
        {
            doc.Joints.Add(new PmxJoint
            {
                Name = reader.ReadText(textEncoding),
                NameEnglish = reader.ReadText(textEncoding),
                Type = (PmxJointType)reader.ReadByte(),
                RigidBodyA = reader.ReadSignedIndex(header.RigidBodyIndexSize),
                RigidBodyB = reader.ReadSignedIndex(header.RigidBodyIndexSize),
                Position = reader.ReadVector3(),
                Rotation = reader.ReadVector3(),
                LinearLowerLimit = reader.ReadVector3(),
                LinearUpperLimit = reader.ReadVector3(),
                AngularLowerLimit = reader.ReadVector3(),
                AngularUpperLimit = reader.ReadVector3(),
                LinearSpring = reader.ReadVector3(),
                AngularSpring = reader.ReadVector3()
            });
        }

        // 10. SoftBodies (PMX 2.1 optional section)
        if (header.Version >= 2.09f && reader.Remaining >= 4)
        {
            int sbCount = reader.ReadInt32();
            doc.SoftBodies = new List<PmxSoftBody>(sbCount);
            for (int i = 0; i < sbCount; i++)
            {
                var sb = new PmxSoftBody
                {
                    Name = reader.ReadText(textEncoding),
                    NameEnglish = reader.ReadText(textEncoding),
                    Shape = reader.ReadByte(),
                    MaterialIndex = reader.ReadSignedIndex(header.MaterialIndexSize),
                    Group = reader.ReadByte(),
                    CollisionMask = reader.ReadUInt16(),
                    Flags = reader.ReadByte(),
                    BLinkDistance = reader.ReadInt32(),
                    ClusterCount = reader.ReadInt32(),
                    TotalMass = reader.ReadSingle(),
                    Margin = reader.ReadSingle(),
                    AeroModel = reader.ReadInt32()
                };
                for (int k = 0; k < 12; k++) sb.ConfigParams[k] = reader.ReadSingle();
                for (int k = 0; k < 6; k++) sb.ClusterParams[k] = reader.ReadSingle();
                for (int k = 0; k < 4; k++) sb.IterationParams[k] = reader.ReadInt32();
                for (int k = 0; k < 3; k++) sb.MaterialParams[k] = reader.ReadSingle();

                int anchorCount = reader.ReadInt32();
                sb.Anchors = new List<PmxSoftBodyAnchor>(anchorCount);
                for (int k = 0; k < anchorCount; k++)
                {
                    sb.Anchors.Add(new PmxSoftBodyAnchor
                    {
                        RigidBodyIndex = reader.ReadSignedIndex(header.RigidBodyIndexSize),
                        VertexIndex = reader.ReadVertexIndex(vtxIdxSize),
                        NearMode = reader.ReadByte()
                    });
                }

                int pinCount = reader.ReadInt32();
                sb.PinVertexIndices = new List<int>(pinCount);
                for (int k = 0; k < pinCount; k++)
                    sb.PinVertexIndices.Add(reader.ReadVertexIndex(vtxIdxSize));

                doc.SoftBodies.Add(sb);
            }
        }

        return doc;
    }

    private ref struct SpanReader(ReadOnlySpan<byte> buffer)
    {
        private readonly ReadOnlySpan<byte> _buffer = buffer;
        private int _pos = 0;

        public readonly int Remaining => _buffer.Length - _pos;

        public void Skip(int count) => _pos += count;

        public byte ReadByte()
        {
            byte v = _buffer[_pos];
            _pos += 1;
            return v;
        }

        public sbyte ReadSByte() => (sbyte)ReadByte();

        public short ReadInt16()
        {
            short v = BinaryPrimitives.ReadInt16LittleEndian(_buffer.Slice(_pos, 2));
            _pos += 2;
            return v;
        }

        public ushort ReadUInt16()
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.Slice(_pos, 2));
            _pos += 2;
            return v;
        }

        public int ReadInt32()
        {
            int v = BinaryPrimitives.ReadInt32LittleEndian(_buffer.Slice(_pos, 4));
            _pos += 4;
            return v;
        }

        public float ReadSingle()
        {
            float v = BinaryPrimitives.ReadSingleLittleEndian(_buffer.Slice(_pos, 4));
            _pos += 4;
            return v;
        }

        public Vector2 ReadVector2()
        {
            float x = ReadSingle();
            float y = ReadSingle();
            return new Vector2(x, y);
        }

        public Vector3 ReadVector3()
        {
            float x = ReadSingle();
            float y = ReadSingle();
            float z = ReadSingle();
            return new Vector3(x, y, z);
        }

        public Vector4 ReadVector4()
        {
            float x = ReadSingle();
            float y = ReadSingle();
            float z = ReadSingle();
            float w = ReadSingle();
            return new Vector4(x, y, z, w);
        }

        public Quaternion ReadQuaternion()
        {
            float x = ReadSingle();
            float y = ReadSingle();
            float z = ReadSingle();
            float w = ReadSingle();
            return new Quaternion(x, y, z, w);
        }

        public int ReadVertexIndex(byte size) => size switch
        {
            1 => ReadByte(),
            2 => ReadUInt16(),
            4 => ReadInt32(),
            _ => throw new InvalidDataException($"非法顶点索引字节宽: {size}")
        };

        public int ReadSignedIndex(byte size) => size switch
        {
            1 => ReadSByte(),
            2 => ReadInt16(),
            4 => ReadInt32(),
            _ => throw new InvalidDataException($"非法索引字节宽: {size}")
        };

        public string ReadText(Encoding encoding)
        {
            int byteLen = ReadInt32();
            if (byteLen <= 0) return string.Empty;
            var slice = _buffer.Slice(_pos, byteLen);
            _pos += byteLen;
            return encoding.GetString(slice);
        }
    }
}
