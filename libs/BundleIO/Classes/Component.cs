using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public abstract class Component : EditorExtension
    {
        public PPtr<GameObject> m_GameObject;

        protected Component() { }   // objects not read from a file (RustBuild's Ferrite shim)

        protected Component(ObjectReader reader) : base(reader)
        {
            m_GameObject = new PPtr<GameObject>(reader);
        }
    }

    /// <summary>Any component class without a dedicated reader, made outside a file (RustBuild's Ferrite shim): its class is
    /// <see cref="Object.type"/>, its fields come from <see cref="Object.VirtualFields"/>.</summary>
    public sealed class VirtualComponent : Component
    {
        public VirtualComponent() { }
    }
}
