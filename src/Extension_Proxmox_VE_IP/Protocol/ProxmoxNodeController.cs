using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Extension_Proxmox_VE_IP.Models;

namespace Extension_Proxmox_VE_IP.Protocol
{
    /// <summary>
    /// Hardware-independent controller for a Proxmox VE node or full Proxmox VE cluster.
    /// Manages polling, UI formatting, cross-node guest power commands, and edge-triggered alerts.
    /// </summary>
    public sealed class ProxmoxNodeController : IDisposable
    {
        public const string IconOnline = "icLightsOnRegular";
        public const string IconAlert = "icAlertRegular";

        public static readonly IReadOnlyCollection<string> DefinedRootPropertyKeys = new[]
        {
            "TileIcon",
            "TileStatus",
            "NodeTitle",
            "CpuAndLoad",
            "MemoryUsage",
            "UptimeAndVersion",
            "GuestsSummary",
            "HealthMessage",
            "GuestList",
            "ControlsEnabled"
        };

        public static readonly IReadOnlyCollection<string> DefinedGuestPropertyKeys = new[]
        {
            "GuestKey",
            "Name",
            "DisplayLabel",
            "Subtitle",
            "StatusLine",
            "ResourcesLine",
            "UptimeLine"
        };

        private readonly ProxmoxAuthConfig _authConfig = new ProxmoxAuthConfig();
        private readonly SemaphoreSlim _ioLock = new SemaphoreSlim(1, 1);
        private readonly object _timerLock = new object();
        private readonly HttpMessageHandler _customMessageHandler;
        private readonly Action<string> _log;

        private string _host = string.Empty;
        private int _port = 8006;
        private string _configuredNodeName = string.Empty;
        private int _pollIntervalSeconds = 10;
        private double _cpuAlertThreshold = 85.0;
        private double _memoryAlertThreshold = 85.0;

        private ProxmoxApiClient _apiClient;
        private Timer _pollTimer;
        private bool _hasInitialPoll;
        private bool _lastOnline;
        private bool _lastHighCpu;
        private bool _lastHighMemory;
        private bool _disposed;

        public ProxmoxNodeUiState CurrentState { get; private set; } = new ProxmoxNodeUiState();

        public event Action<ProxmoxNodeUiState> StateChanged;
        public event EventHandler NodeOnline;
        public event EventHandler NodeOffline;
        public event EventHandler HighCpuDetected;
        public event EventHandler HighMemoryDetected;

        public ProxmoxNodeController(HttpMessageHandler customMessageHandler = null, Action<string> log = null)
        {
            _customMessageHandler = customMessageHandler;
            _log = log;
        }

        public void Initialize(string host, int port)
        {
            _host = (host ?? string.Empty).Trim();
            _port = port > 0 && port <= 65535 ? port : 8006;
            RebuildApiClient();

            CurrentState.NodeTitle = $"Proxmox VE ({_host})";
            StateChanged?.Invoke(CurrentState);
        }

        public void ApplyUserAttribute(string attributeId, string attributeValue)
        {
            if (string.IsNullOrEmpty(attributeId))
                return;

            var value = (attributeValue ?? string.Empty).Trim();

            switch (attributeId)
            {
                case "ApiTokenId":
                    _authConfig.ApiTokenId = value;
                    _apiClient?.UpdateAuth(_authConfig);
                    break;

                case "ApiTokenSecret":
                    _authConfig.ApiTokenSecret = value;
                    _apiClient?.UpdateAuth(_authConfig);
                    break;

                case "NodeName":
                    _configuredNodeName = value;
                    _apiClient?.SetConfiguredNodeName(value);
                    break;

                case "PollIntervalSeconds":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var poll))
                    {
                        _pollIntervalSeconds = Clamp(poll, 5, 120);
                        RestartPollingTimerIfRunning();
                    }
                    break;

                case "CpuAlertThresholdPercent":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cpuThresh))
                        _cpuAlertThreshold = Math.Max(1.0, Math.Min(100.0, cpuThresh));
                    break;

                case "MemoryAlertThresholdPercent":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var memThresh))
                        _memoryAlertThreshold = Math.Max(1.0, Math.Min(100.0, memThresh));
                    break;

                case "IgnoreSslErrors":
                    if (bool.TryParse(value, out var ignoreSsl))
                    {
                        _authConfig.IgnoreSslErrors = ignoreSsl;
                        RebuildApiClient();
                    }
                    break;
            }
        }

        public void StartPolling()
        {
            if (_disposed)
                return;

            if (_apiClient == null && !string.IsNullOrWhiteSpace(_host))
                RebuildApiClient();

            lock (_timerLock)
            {
                _pollTimer?.Dispose();
                var period = TimeSpan.FromSeconds(_pollIntervalSeconds);
                _pollTimer = new Timer(_ => _ = PollOnceAsync(), null, period, period);
            }

            Task.Run(() => PollOnceAsync());
        }

        public void StopPolling()
        {
            lock (_timerLock)
            {
                _pollTimer?.Dispose();
                _pollTimer = null;
            }

            SetOfflineState("Disconnected", fireOfflineEvent: false);
        }

        public async Task PollOnceAsync()
        {
            if (_disposed || _apiClient == null)
                return;

            await _ioLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await RefreshUnlockedAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"ProxmoxNodeController poll error: {ex.Message}");
                SetOfflineState($"Offline ({ex.Message})", fireOfflineEvent: true);
            }
            finally
            {
                _ioLock.Release();
            }
        }

        public Task ExecuteGuestActionByKeyAsync(string guestKey, string action)
        {
            if (!TryParseGuestKey(guestKey, out var nodeName, out var guestType, out var vmId))
                throw new ArgumentException($"Invalid guest key '{guestKey}'. Expected 'node:qemu:100' or 'qemu:100'.", nameof(guestKey));

            return ExecuteGuestActionAsync(nodeName, guestType, vmId, action);
        }

        public Task ExecuteGuestActionAsync(ProxmoxGuestType guestType, int vmId, string action) =>
            ExecuteGuestActionAsync(string.Empty, guestType, vmId, action);

        public async Task ExecuteGuestActionAsync(string nodeName, ProxmoxGuestType guestType, int vmId, string action)
        {
            if (_apiClient == null)
                throw new InvalidOperationException("Proxmox VE host is not initialized.");

            await _ioLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _apiClient.ExecuteGuestActionAsync(nodeName, guestType, vmId, action).ConfigureAwait(false);
                await RefreshUnlockedAsync().ConfigureAwait(false);
            }
            finally
            {
                _ioLock.Release();
            }
        }

        public async Task ExecuteNodeCommandAsync(string command)
        {
            if (_apiClient == null)
                throw new InvalidOperationException("Proxmox VE host is not initialized.");

            await _ioLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _apiClient.ExecuteNodeCommandAsync(command).ConfigureAwait(false);
                CurrentState.HealthMessage = $"Status: Node {command} initiated...";
                StateChanged?.Invoke(CurrentState);
            }
            finally
            {
                _ioLock.Release();
            }
        }

        /// <summary>
        /// Parses either "pve02:qemu:108" (Cluster mode) or "qemu:108" (Single-Node mode).
        /// </summary>
        public static bool TryParseGuestKey(string guestKey, out string nodeName, out ProxmoxGuestType guestType, out int vmId)
        {
            nodeName = string.Empty;
            guestType = ProxmoxGuestType.Qemu;
            vmId = 0;

            if (string.IsNullOrWhiteSpace(guestKey))
                return false;

            var parts = guestKey.Split(':');
            string typeStr;
            string idStr;

            if (parts.Length == 3)
            {
                nodeName = parts[0].Trim();
                typeStr = parts[1].Trim();
                idStr = parts[2].Trim();
            }
            else if (parts.Length == 2)
            {
                typeStr = parts[0].Trim();
                idStr = parts[1].Trim();
            }
            else
            {
                return false;
            }

            if (string.Equals(typeStr, "qemu", StringComparison.OrdinalIgnoreCase))
                guestType = ProxmoxGuestType.Qemu;
            else if (string.Equals(typeStr, "lxc", StringComparison.OrdinalIgnoreCase))
                guestType = ProxmoxGuestType.Lxc;
            else
                return false;

            return int.TryParse(idStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out vmId) && vmId > 0;
        }

        private async Task RefreshUnlockedAsync()
        {
            if (_apiClient.IsClusterMode)
            {
                var snapshot = await _apiClient.GetClusterSnapshotAsync().ConfigureAwait(false);
                ApplyOnlineState(snapshot.Summary, snapshot.Guests);
            }
            else
            {
                var nodeStatus = await _apiClient.GetNodeStatusAsync().ConfigureAwait(false);
                var guests = await _apiClient.GetGuestsAsync().ConfigureAwait(false);
                ApplyOnlineState(nodeStatus, guests);
            }
        }

        private void ApplyOnlineState(ProxmoxNodeStatus node, List<ProxmoxGuestInfo> guests)
        {
            var prevOnline = _lastOnline;
            var prevHighCpu = _lastHighCpu;
            var prevHighMem = _lastHighMemory;
            var hadInitial = _hasInitialPoll;

            var runningCount = guests.Count(g => g.IsRunning);
            var totalCount = guests.Count;
            var highCpu = node.CpuPercent >= _cpuAlertThreshold;
            var highMem = node.MemoryPercent >= _memoryAlertThreshold;
            var hasOfflineNodes = node.IsClusterMode && node.TotalNodesCount > 0 && node.OnlineNodesCount < node.TotalNodesCount;

            var usedGb = BytesToGiB(node.MemoryUsedBytes);
            var totalGb = BytesToGiB(node.MemoryTotalBytes);
            var cpuText = node.CpuPercent.ToString("F1", CultureInfo.InvariantCulture);
            var memPctText = node.MemoryPercent.ToString("F1", CultureInfo.InvariantCulture);

            string healthMessage;
            if (highCpu && highMem)
                healthMessage = $"Alert: High CPU ({cpuText}%) & High RAM ({memPctText}%)";
            else if (highCpu)
                healthMessage = $"Alert: High CPU Usage ({cpuText}%)";
            else if (highMem)
                healthMessage = $"Alert: High Memory Usage ({memPctText}%)";
            else if (hasOfflineNodes)
                healthMessage = $"Warning: {node.OnlineNodesCount}/{node.TotalNodesCount} Cluster Nodes Online";
            else
                healthMessage = "Status: Healthy";

            var showNodeBadge = node.IsClusterMode && node.TotalNodesCount > 1;
            var uiGuests = guests.Select(g => FormatGuestUiItem(g, showNodeBadge)).ToList();

            var nodeTitle = node.IsClusterMode
                ? $"Proxmox Cluster ({node.OnlineNodesCount}/{node.TotalNodesCount} Nodes Online)"
                : $"Node: {node.NodeName} ({_host})";

            var cpuAndLoad = node.LoadAverage1m.HasValue
                ? $"CPU: {cpuText}%  |  Load: {node.LoadAverage1m.Value.ToString("F2", CultureInfo.InvariantCulture)}"
                : $"Cluster CPU: {cpuText}%  |  Nodes: {node.OnlineNodesCount}/{node.TotalNodesCount}";

            var uptimeLine = string.IsNullOrEmpty(node.PveVersion)
                ? $"Uptime: {FormatUptime(node.UptimeSeconds)}"
                : $"Uptime: {FormatUptime(node.UptimeSeconds)}  |  {ShortPveVersion(node.PveVersion)}";

            var state = new ProxmoxNodeUiState
            {
                Connected = true,
                ControlsEnabled = true,
                TileIcon = (highCpu || highMem) ? IconAlert : IconOnline,
                TileStatus = $"{runningCount}/{totalCount} Running · CPU {Math.Round(node.CpuPercent).ToString(CultureInfo.InvariantCulture)}%",
                NodeTitle = nodeTitle,
                CpuAndLoad = cpuAndLoad,
                MemoryUsage = $"RAM: {usedGb.ToString("F1", CultureInfo.InvariantCulture)} / {totalGb.ToString("F1", CultureInfo.InvariantCulture)} GiB ({memPctText}%)",
                UptimeAndVersion = uptimeLine,
                GuestsSummary = $"Running: {runningCount} of {totalCount}  (VMs: {guests.Count(g => g.Type == ProxmoxGuestType.Qemu)}, LXCs: {guests.Count(g => g.Type == ProxmoxGuestType.Lxc)})",
                HealthMessage = healthMessage,
                Guests = uiGuests
            };

            CurrentState = state;
            StateChanged?.Invoke(state);

            _lastOnline = true;
            _lastHighCpu = highCpu;
            _lastHighMemory = highMem;
            _hasInitialPoll = true;

            if (hadInitial && !prevOnline)
                NodeOnline?.Invoke(this, EventArgs.Empty);

            if (hadInitial && highCpu && !prevHighCpu)
                HighCpuDetected?.Invoke(this, EventArgs.Empty);

            if (hadInitial && highMem && !prevHighMem)
                HighMemoryDetected?.Invoke(this, EventArgs.Empty);
        }

        private void SetOfflineState(string reason, bool fireOfflineEvent)
        {
            var wasOnline = _lastOnline;
            var hadInitial = _hasInitialPoll;

            CurrentState.Connected = false;
            CurrentState.ControlsEnabled = false;
            CurrentState.TileIcon = IconAlert;
            CurrentState.TileStatus = "Offline";
            CurrentState.HealthMessage = reason;
            StateChanged?.Invoke(CurrentState);

            _lastOnline = false;
            _hasInitialPoll = true;

            if (fireOfflineEvent && hadInitial && wasOnline)
                NodeOffline?.Invoke(this, EventArgs.Empty);
        }

        private static ProxmoxGuestUiItem FormatGuestUiItem(ProxmoxGuestInfo guest, bool includeNodeName)
        {
            var statusLabel = guest.IsRunning ? "Running" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(guest.Status);
            var memUsedGb = BytesToGiB(guest.MemoryUsedBytes).ToString("F2", CultureInfo.InvariantCulture);
            var memMaxGb = BytesToGiB(guest.MemoryMaxBytes).ToString("F2", CultureInfo.InvariantCulture);

            var nodeTag = includeNodeName && !string.IsNullOrEmpty(guest.NodeName)
                ? $" · {guest.NodeName}"
                : string.Empty;

            var statusLine = !string.IsNullOrEmpty(guest.NodeName)
                ? $"State: {statusLabel}  |  {guest.TypeBadge} {guest.VmId} @ {guest.NodeName}"
                : $"State: {statusLabel}  |  Type: {guest.TypeBadge} (ID {guest.VmId})";

            return new ProxmoxGuestUiItem
            {
                GuestKey = guest.GuestKey,
                Name = guest.Name,
                DisplayLabel = $"[{guest.TypeBadge} {guest.VmId}{nodeTag}] {guest.Name} ({statusLabel})",
                Subtitle = $"{guest.TypeBadge} {guest.VmId}{nodeTag} · {statusLabel}",
                StatusLine = statusLine,
                ResourcesLine = guest.IsRunning
                    ? $"CPU: {guest.CpuPercent.ToString("F1", CultureInfo.InvariantCulture)}%  |  RAM: {memUsedGb} / {memMaxGb} GiB"
                    : $"Allocated RAM: {memMaxGb} GiB",
                UptimeLine = guest.IsRunning
                    ? $"Uptime: {FormatUptime(guest.UptimeSeconds)}"
                    : "Uptime: Stopped"
            };
        }

        public static string FormatUptime(long totalSeconds)
        {
            if (totalSeconds <= 0)
                return "0m";

            var ts = TimeSpan.FromSeconds(totalSeconds);
            if (ts.Days > 0)
                return $"{ts.Days}d {ts.Hours}h {ts.Minutes}m";
            if (ts.Hours > 0)
                return $"{ts.Hours}h {ts.Minutes}m";
            return $"{ts.Minutes}m";
        }

        private static double BytesToGiB(long bytes) => bytes / (1024.0 * 1024.0 * 1024.0);

        private static string ShortPveVersion(string rawVersion)
        {
            var slash = rawVersion.IndexOf('/');
            if (slash >= 0 && slash + 1 < rawVersion.Length)
            {
                var rest = rawVersion.Substring(slash + 1);
                var nextSlash = rest.IndexOf('/');
                return "PVE " + (nextSlash > 0 ? rest.Substring(0, nextSlash) : rest);
            }
            return rawVersion;
        }

        private void RebuildApiClient()
        {
            _apiClient?.Dispose();
            if (!string.IsNullOrWhiteSpace(_host))
            {
                _apiClient = new ProxmoxApiClient(_host, _port, _authConfig, _configuredNodeName, _customMessageHandler);
            }
        }

        private void RestartPollingTimerIfRunning()
        {
            lock (_timerLock)
            {
                if (_pollTimer != null)
                {
                    var period = TimeSpan.FromSeconds(_pollIntervalSeconds);
                    _pollTimer.Change(period, period);
                }
            }
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            lock (_timerLock)
            {
                _pollTimer?.Dispose();
                _pollTimer = null;
            }
            _apiClient?.Dispose();
            _ioLock.Dispose();
        }
    }
}
