using System;

namespace PhoneCorner
{
    internal sealed class KvmMode : IPhoneMode
    {
        public KvmMode(Settings s) { }
        public string Name { get { return "KVM"; } }
        public string Status { get { return "not implemented yet"; } }
        public event Action StatusChanged { add { } remove { } }
        public void Start() { }
        public void ToggleVisible() { }
        public void Reconnect() { }
        public void Relayout() { }
        public void Dispose() { }
    }
}
