using System;
using System.Collections.Generic;
using Crestron.RAD.Common.Attributes.Programming;
using Crestron.RAD.Common.Enums;
using Crestron.RAD.Common.Interfaces;
using Crestron.RAD.Common.Interfaces.ExtensionDevice;
using Crestron.RAD.DeviceTypes.ExtensionDevice;
using Extension_Proxmox_VE_IP.Models;
using Extension_Proxmox_VE_IP.Protocol;

namespace Extension_Proxmox_VE_IP
{
    /// <summary>
    /// Crestron Home Extension Driver for Proxmox VE Nodes.
    /// Displays live node metrics (CPU, RAM, Uptime, Version), a dynamic list of QEMU VMs
    /// and LXC containers with power controls, and Crestron Home programmable operations &amp; events.
    /// </summary>
    public class ProxmoxNodeDriver : AExtensionDevice, ITcp2, IConnection
    {
        private const string PropTileIcon = "TileIcon";
        private const string PropTileStatus = "TileStatus";
        private const string PropNodeTitle = "NodeTitle";
        private const string PropCpuAndLoad = "CpuAndLoad";
        private const string PropMemoryUsage = "MemoryUsage";
        private const string PropUptimeAndVersion = "UptimeAndVersion";
        private const string PropGuestsSummary = "GuestsSummary";
        private const string PropHealthMessage = "HealthMessage";
        private const string PropGuestList = "GuestList";
        private const string PropControlsEnabled = "ControlsEnabled";

        private const string GuestPropKey = "GuestKey";
        private const string GuestPropName = "Name";
        private const string GuestPropDisplayLabel = "DisplayLabel";
        private const string GuestPropSubtitle = "Subtitle";
        private const string GuestPropStatusLine = "StatusLine";
        private const string GuestPropResourcesLine = "ResourcesLine";
        private const string GuestPropUptimeLine = "UptimeLine";

        private const string CmdStartGuest = "StartGuest";
        private const string CmdShutdownGuest = "ShutdownGuest";
        private const string CmdRebootGuest = "RebootGuest";
        private const string CmdStopGuest = "StopGuest";
        private const string CmdRefreshStatus = "RefreshStatus";
        private const string CmdRebootNode = "RebootNode";
        private const string CmdShutdownNode = "ShutdownNode";

        private readonly PropertyValue<string> _tileIcon;
        private readonly PropertyValue<string> _tileStatus;
        private readonly PropertyValue<string> _nodeTitle;
        private readonly PropertyValue<string> _cpuAndLoad;
        private readonly PropertyValue<string> _memoryUsage;
        private readonly PropertyValue<string> _uptimeAndVersion;
        private readonly PropertyValue<string> _guestsSummary;
        private readonly PropertyValue<string> _healthMessage;
        private readonly PropertyValue<bool> _controlsEnabled;

        private readonly ClassDefinition _guestClass;
        private readonly ObjectList _guestList;
        private readonly Dictionary<string, ObjectValue> _guestObjectsByKey = new Dictionary<string, ObjectValue>(StringComparer.OrdinalIgnoreCase);
        private readonly object _uiLock = new object();

        private readonly ProxmoxNodeController _controller;
        private bool _disposed;

        #region Crestron Home Programmable Events

        [ProgrammableEvent("^EventNodeOnline")]
        public event EventHandler NodeOnline;

        [ProgrammableEvent("^EventNodeOffline")]
        public event EventHandler NodeOffline;

        [ProgrammableEvent("^EventHighCpu")]
        public event EventHandler HighCpuDetected;

        [ProgrammableEvent("^EventHighMemory")]
        public event EventHandler HighMemoryDetected;

        #endregion

        public ProxmoxNodeDriver()
        {
            _tileIcon = CreateProperty<string>(new PropertyDefinition(PropTileIcon, string.Empty, DevicePropertyType.String));
            _tileStatus = CreateProperty<string>(new PropertyDefinition(PropTileStatus, string.Empty, DevicePropertyType.String));
            _nodeTitle = CreateProperty<string>(new PropertyDefinition(PropNodeTitle, string.Empty, DevicePropertyType.String));
            _cpuAndLoad = CreateProperty<string>(new PropertyDefinition(PropCpuAndLoad, string.Empty, DevicePropertyType.String));
            _memoryUsage = CreateProperty<string>(new PropertyDefinition(PropMemoryUsage, string.Empty, DevicePropertyType.String));
            _uptimeAndVersion = CreateProperty<string>(new PropertyDefinition(PropUptimeAndVersion, string.Empty, DevicePropertyType.String));
            _guestsSummary = CreateProperty<string>(new PropertyDefinition(PropGuestsSummary, string.Empty, DevicePropertyType.String));
            _healthMessage = CreateProperty<string>(new PropertyDefinition(PropHealthMessage, string.Empty, DevicePropertyType.String));
            _controlsEnabled = CreateProperty<bool>(new PropertyDefinition(PropControlsEnabled, string.Empty, DevicePropertyType.Boolean));

            _guestClass = CreateClassDefinition("GuestItem");
            _guestClass.AddProperty(new PropertyDefinition(GuestPropKey, string.Empty, DevicePropertyType.String));
            _guestClass.AddProperty(new PropertyDefinition(GuestPropName, string.Empty, DevicePropertyType.String));
            _guestClass.AddProperty(new PropertyDefinition(GuestPropDisplayLabel, string.Empty, DevicePropertyType.String));
            _guestClass.AddProperty(new PropertyDefinition(GuestPropSubtitle, string.Empty, DevicePropertyType.String));
            _guestClass.AddProperty(new PropertyDefinition(GuestPropStatusLine, string.Empty, DevicePropertyType.String));
            _guestClass.AddProperty(new PropertyDefinition(GuestPropResourcesLine, string.Empty, DevicePropertyType.String));
            _guestClass.AddProperty(new PropertyDefinition(GuestPropUptimeLine, string.Empty, DevicePropertyType.String));

            _guestList = CreateList(new PropertyDefinition(PropGuestList, string.Empty, DevicePropertyType.ObjectList, _guestClass));

            _controller = new ProxmoxNodeController(log: Log);
            _controller.StateChanged += ApplyUiState;
            _controller.NodeOnline += (s, e) => NodeOnline?.Invoke(this, e);
            _controller.NodeOffline += (s, e) => NodeOffline?.Invoke(this, e);
            _controller.HighCpuDetected += (s, e) => HighCpuDetected?.Invoke(this, e);
            _controller.HighMemoryDetected += (s, e) => HighMemoryDetected?.Invoke(this, e);

            ApplyUiState(_controller.CurrentState);
        }

        #region ITcp2 & IConnection

        public void Initialize(string ipAddress, int port)
        {
            if (DeviceProtocol == null)
            {
                var transport = new ProxmoxNullTransport();
                ConnectionTransport = transport;
                DeviceProtocol = new ProxmoxProtocolAdapter(transport, Id, _controller.ApplyUserAttribute);
            }

            _controller.Initialize(ipAddress, port > 0 ? port : 8006);
        }

        public override void Connect()
        {
            if (!_disposed)
            {
                _controller.StartPolling();
            }
        }

        public override void Disconnect()
        {
            _controller.StopPolling();
        }

        public override void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _controller.Dispose();
            base.Dispose();
        }

        #endregion

        #region AExtensionDevice Overrides

        protected override IOperationResult DoCommand(string command, string[] parameters)
        {
            if (_disposed)
                return new OperationResult(OperationResultCode.Error, "Driver is disposed.");

            try
            {
                switch (command)
                {
                    case CmdStartGuest:
                        RequireParam(parameters, out var startKey);
                        _controller.ExecuteGuestActionByKeyAsync(startKey, "start").GetAwaiter().GetResult();
                        return new OperationResult(OperationResultCode.Success);

                    case CmdShutdownGuest:
                        RequireParam(parameters, out var shutdownKey);
                        _controller.ExecuteGuestActionByKeyAsync(shutdownKey, "shutdown").GetAwaiter().GetResult();
                        return new OperationResult(OperationResultCode.Success);

                    case CmdRebootGuest:
                        RequireParam(parameters, out var rebootKey);
                        _controller.ExecuteGuestActionByKeyAsync(rebootKey, "reboot").GetAwaiter().GetResult();
                        return new OperationResult(OperationResultCode.Success);

                    case CmdStopGuest:
                        RequireParam(parameters, out var stopKey);
                        _controller.ExecuteGuestActionByKeyAsync(stopKey, "stop").GetAwaiter().GetResult();
                        return new OperationResult(OperationResultCode.Success);

                    case CmdRefreshStatus:
                        _controller.PollOnceAsync().GetAwaiter().GetResult();
                        return new OperationResult(OperationResultCode.Success);

                    case CmdRebootNode:
                        _controller.ExecuteNodeCommandAsync("reboot").GetAwaiter().GetResult();
                        return new OperationResult(OperationResultCode.Success);

                    case CmdShutdownNode:
                        _controller.ExecuteNodeCommandAsync("shutdown").GetAwaiter().GetResult();
                        return new OperationResult(OperationResultCode.Success);

                    default:
                        return new OperationResult(OperationResultCode.Error, $"Unknown command: {command}");
                }
            }
            catch (Exception ex)
            {
                Log($"ProxmoxNodeDriver DoCommand({command}) error: {ex.Message}");
                return new OperationResult(OperationResultCode.Error, ex.Message);
            }
        }

        protected override IOperationResult SetDriverPropertyValue<T>(string propertyKey, T value)
        {
            return new OperationResult(OperationResultCode.Error, $"Property '{propertyKey}' is read-only.");
        }

        protected override IOperationResult SetDriverPropertyValue<T>(string objectId, string propertyKey, T value)
        {
            return new OperationResult(OperationResultCode.Error, $"Object property '{propertyKey}' is read-only.");
        }

        #endregion

        #region Crestron Home Programmable Operations

        [ProgrammableOperation("Start VM (QEMU)")]
        public void StartVm([Display("VMID")] [Min(100)] [Max(999999999)] [Default(100)] int vmId) =>
            _controller.ExecuteGuestActionAsync(ProxmoxGuestType.Qemu, vmId, "start").GetAwaiter().GetResult();

        [ProgrammableOperation("Shutdown VM (QEMU)")]
        public void ShutdownVm([Display("VMID")] [Min(100)] [Max(999999999)] [Default(100)] int vmId) =>
            _controller.ExecuteGuestActionAsync(ProxmoxGuestType.Qemu, vmId, "shutdown").GetAwaiter().GetResult();

        [ProgrammableOperation("Reboot VM (QEMU)")]
        public void RebootVm([Display("VMID")] [Min(100)] [Max(999999999)] [Default(100)] int vmId) =>
            _controller.ExecuteGuestActionAsync(ProxmoxGuestType.Qemu, vmId, "reboot").GetAwaiter().GetResult();

        [ProgrammableOperation("Force Stop VM (QEMU)")]
        public void ForceStopVm([Display("VMID")] [Min(100)] [Max(999999999)] [Default(100)] int vmId) =>
            _controller.ExecuteGuestActionAsync(ProxmoxGuestType.Qemu, vmId, "stop").GetAwaiter().GetResult();

        [ProgrammableOperation("Start Container (LXC)")]
        public void StartContainer([Display("CT ID")] [Min(100)] [Max(999999999)] [Default(200)] int vmId) =>
            _controller.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, vmId, "start").GetAwaiter().GetResult();

        [ProgrammableOperation("Shutdown Container (LXC)")]
        public void ShutdownContainer([Display("CT ID")] [Min(100)] [Max(999999999)] [Default(200)] int vmId) =>
            _controller.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, vmId, "shutdown").GetAwaiter().GetResult();

        [ProgrammableOperation("Reboot Container (LXC)")]
        public void RebootContainer([Display("CT ID")] [Min(100)] [Max(999999999)] [Default(200)] int vmId) =>
            _controller.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, vmId, "reboot").GetAwaiter().GetResult();

        [ProgrammableOperation("Force Stop Container (LXC)")]
        public void ForceStopContainer([Display("CT ID")] [Min(100)] [Max(999999999)] [Default(200)] int vmId) =>
            _controller.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, vmId, "stop").GetAwaiter().GetResult();

        [ProgrammableOperation("Refresh Node Status")]
        public void RefreshStatus() =>
            _controller.PollOnceAsync().GetAwaiter().GetResult();

        #endregion

        private void ApplyUiState(ProxmoxNodeUiState state)
        {
            lock (_uiLock)
            {
                Connected = state.Connected;
                _controlsEnabled.Value = state.ControlsEnabled;
                _tileIcon.Value = state.TileIcon;
                _tileStatus.Value = state.TileStatus;
                _nodeTitle.Value = state.NodeTitle;
                _cpuAndLoad.Value = state.CpuAndLoad;
                _memoryUsage.Value = state.MemoryUsage;
                _uptimeAndVersion.Value = state.UptimeAndVersion;
                _guestsSummary.Value = state.GuestsSummary;
                _healthMessage.Value = state.HealthMessage;

                SyncGuestList(state.Guests);
                Commit();
            }
        }

        private void SyncGuestList(List<ProxmoxGuestUiItem> guests)
        {
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in guests)
            {
                seenKeys.Add(item.GuestKey);

                if (!_guestObjectsByKey.TryGetValue(item.GuestKey, out var obj))
                {
                    obj = CreateObject(_guestClass);
                    _guestObjectsByKey[item.GuestKey] = obj;
                    _guestList.AddObject(obj);
                }

                obj.GetValue<string>(GuestPropKey).Value = item.GuestKey;
                obj.GetValue<string>(GuestPropName).Value = item.Name;
                obj.GetValue<string>(GuestPropDisplayLabel).Value = item.DisplayLabel;
                obj.GetValue<string>(GuestPropSubtitle).Value = item.Subtitle;
                obj.GetValue<string>(GuestPropStatusLine).Value = item.StatusLine;
                obj.GetValue<string>(GuestPropResourcesLine).Value = item.ResourcesLine;
                obj.GetValue<string>(GuestPropUptimeLine).Value = item.UptimeLine;
            }

            var staleKeys = new List<string>();
            foreach (var existingKey in _guestObjectsByKey.Keys)
            {
                if (!seenKeys.Contains(existingKey))
                    staleKeys.Add(existingKey);
            }

            foreach (var staleKey in staleKeys)
            {
                var staleObj = _guestObjectsByKey[staleKey];
                _guestList.RemoveObject(staleObj.Id);
                DeleteProperty(staleObj);
                _guestObjectsByKey.Remove(staleKey);
            }
        }

        private static void RequireParam(string[] parameters, out string first)
        {
            if (parameters == null || parameters.Length == 0 || string.IsNullOrWhiteSpace(parameters[0]))
                throw new ArgumentException("Missing required guest key parameter.");
            first = parameters[0];
        }
    }
}
