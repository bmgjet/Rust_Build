using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public sealed class SkinnedMeshRenderer : Renderer
    {
        public PPtr<Mesh> m_Mesh;
        public PPtr<Transform>[] m_Bones;
        public float[] m_BlendShapeWeights;
        public PPtr<Transform> m_RootBone;

        public SkinnedMeshRenderer(ObjectReader reader) : base(reader)
        {
            if (version[0] >= 6000) // Unity 6 (Rust client 6000.3.15)
            {
                int m_Quality6 = reader.ReadInt32();
                var m_UpdateWhenOffscreen6 = reader.ReadBoolean();
                var m_SkinnedMotionVectors6 = reader.ReadBoolean();
                reader.AlignStream(); // meta 0x4000: align after m_SkinnedMotionVectors
                m_Mesh = new PPtr<Mesh>(reader);
                m_Bones = new PPtr<Transform>[reader.ReadInt32()];
                for (int b = 0; b < m_Bones.Length; b++)
                    m_Bones[b] = new PPtr<Transform>(reader);
                m_BlendShapeWeights = reader.ReadSingleArray();
                m_RootBone = new PPtr<Transform>(reader);
                var m_AABB_Center = reader.ReadVector3();
                var m_AABB_Extent = reader.ReadVector3();
                var m_DirtyAABB = reader.ReadBoolean();
                reader.AlignStream();
                return;
            }

            int m_Quality = reader.ReadInt32();
            var m_UpdateWhenOffscreen = reader.ReadBoolean();
            var m_SkinNormals = reader.ReadBoolean(); //3.1.0 and below
            reader.AlignStream();

            if (version[0] == 2 && version[1] < 6) //2.6 down
            {
                var m_DisableAnimationWhenOffscreen = new PPtr<Animation>(reader);
            }

            m_Mesh = new PPtr<Mesh>(reader);

            m_Bones = new PPtr<Transform>[reader.ReadInt32()];
            for (int b = 0; b < m_Bones.Length; b++)
            {
                m_Bones[b] = new PPtr<Transform>(reader);
            }

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                m_BlendShapeWeights = reader.ReadSingleArray();
            }
        }
    }
}
