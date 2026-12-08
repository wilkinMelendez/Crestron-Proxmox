using System;
using System.Globalization;
using Crestron.RAD.Common.BasicDriver;
using Crestron.RAD.Common.Transports;

namespace Extension_Proxmox_VE_IP.Protocol
{
    /// <summary>
    /// Minimal RAD protocol adapter so Crestron Home forwards UserAttributes
    /// (API Token ID/Secret, NodeName, PollIntervalSeconds, thresholds) to ProxmoxNodeController.
    /// </summary>
    internal sealed class ProxmoxProtocolAdapter : ABaseDriverProtocol
    {
        private readonly Action<string, string> _onUserAttributeChanged;

        public ProxmoxProtocolAdapter(ISerialTransport transport, byte id, Action<string, string> onUserAttributeChanged)
            : base(transport, id)
        {
            _onUserAttributeChanged = onUserAttributeChanged ?? throw new ArgumentNullException(nameof(onUserAttributeChanged));
        }

        public override void SetUserAttribute(string attributeId, string attributeValue)
        {
            _onUserAttributeChanged(attributeId, attributeValue);
        }

        public override void SetUserAttribute(string attributeId, ushort attributeValue)
        {
            _onUserAttributeChanged(attributeId, attributeValue.ToString(CultureInfo.InvariantCulture));
        }

        public override void SetUserAttribute(string attributeId, bool attributeValue)
        {
            _onUserAttributeChanged(attributeId, attributeValue.ToString());
        }

        protected override void ConnectionChangedEvent(bool connection)
        {
        }

        protected override void ChooseDeconstructMethod(ValidatedRxData validatedData)
        {
        }
    }

    internal sealed class ProxmoxNullTransport : ATransportDriver
    {
        public override void SendMethod(string message, object[] paramaters)
        {
        }

        public override void Start()
        {
        }

        public override void Stop()
        {
        }
    }
}
