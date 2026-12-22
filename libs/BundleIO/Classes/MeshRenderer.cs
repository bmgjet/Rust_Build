using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public sealed class MeshRenderer : Renderer
    {
        public MeshRenderer(ObjectReader reader) : base(reader)
        {
            if (version[0] >= 6000) // Unity 6 (Rust client 6000.3.15)
            {
                m_AdditionalVertexStreams = new PPtr<Mesh>(reader);
                m_EnlightenVertexStream = new PPtr<Mesh>(reader);
            }
        }
    }
}
