using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public sealed class GameObject : EditorExtension
    {
        public PPtr<Component>[] m_Components;
        public string m_Name;
        public int m_Layer;   // Unity layer index (layer 21 = "Volumes")
        public ushort m_Tag;
        public bool m_IsActive = true;   // inactive objects (state variants, disabled LODs) are not drawn by Unity

        public Transform m_Transform;
        public MeshRenderer m_MeshRenderer;
        public MeshFilter m_MeshFilter;
        public SkinnedMeshRenderer m_SkinnedMeshRenderer;
        public Animator m_Animator;
        public Animation m_Animation;

        /// <summary>A stand-in GameObject with no components and no file behind it: a prefab path that is not in the
        /// game's bundles (RustBuild's imported 3D models) still resolves to something, so every placement path works.</summary>
        public GameObject(string name, long pathID)
        {
            m_Name = name; m_PathID = pathID; type = ClassIDType.GameObject;
            m_Components = System.Array.Empty<PPtr<Component>>();
            version = new[] { 2022, 3, 0, 0 };
        }

        public GameObject(ObjectReader reader) : base(reader)
        {
            int m_Component_size = reader.ReadInt32();
            m_Components = new PPtr<Component>[m_Component_size];
            for (int i = 0; i < m_Component_size; i++)
            {
                if ((version[0] == 5 && version[1] < 5) || version[0] < 5) //5.5 down
                {
                    int first = reader.ReadInt32();
                }
                m_Components[i] = new PPtr<Component>(reader);
            }

            m_Layer = reader.ReadInt32();
            m_Name = reader.ReadAlignedString();
            try
            {
                if (reader.Position + 3 <= reader.byteStart + reader.byteSize)
                {
                    m_Tag = reader.ReadUInt16();
                    m_IsActive = reader.ReadBoolean();
                }
            }
            catch { m_IsActive = true; }
        }

        /// <summary>Resolve component links on demand (works without a full ReadAssets pass).</summary>
        public void EnsureLinks()
        {
            foreach (var pptr in m_Components)
            {
                if (pptr.TryGet(out var comp))
                {
                    switch (comp)
                    {
                        case Transform t: m_Transform = t; break;
                        case MeshRenderer mr: m_MeshRenderer = mr; break;
                        case MeshFilter mf: m_MeshFilter = mf; break;
                        case SkinnedMeshRenderer smr: m_SkinnedMeshRenderer = smr; break;
                        case Animator a: m_Animator = a; break;
                        case Animation an: m_Animation = an; break;
                    }
                }
            }
        }
    }
}
