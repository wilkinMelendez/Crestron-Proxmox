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
    /// Hardware-independent controller for a Proxmox VE node.
    /// Manages polling, UI formatting, guest power commands, and edge-triggered health events.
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
                var nodeStatus = await _apiClient.GetNodeStatusAsync().ConfigureAwait(false);
                var guests = await _apiClient.GetGuestsAsync().ConfigureAwait(false);
                ApplyOnlineState(nodeStatus, guests);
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
            if (!TryParseGuestKey(guestKey, out var guestType, out var vmId))
                throw new ArgumentException($"Invalid guest key '{guestKey}'. Expected format 'qemu:100' or 'lxc:200'.", nameof(guestKey));

            return ExecuteGuestActionAsync(guestType, vmId, action);
        }

        public async Task ExecuteGuestActionAsync(ProxmoxGuestType guestType, int vmId, string action)
        {
            if (_apiClient == null)
                throw new InvalidOperationException("Proxmox VE host is not initialized.");

            await _ioLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _apiClient.ExecuteGuestActionAsync(guestType, vmId, action).ConfigureAwait(false);
                var nodeStatus = await _apiClient.GetNodeStatusAsync().ConfigureAwait(false);
                var guests = await _apiClient.GetGuestsAsync().ConfigureAwait(false);
                ApplyOnlineState(nodeStatus, guests);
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

        public static bool TryParseGuestKey(string guestKey, out ProxmoxGuestType guestType, out int vmId)
        {
            guestType = ProxmoxGuestType.Qemu;
            vmId = 0;

            if (string.IsNullOrWhiteSpace(guestKey))
                return false;

            var parts = guestKey.Split(':');
            if (parts.Length != 2)
                return false;

            if (string.Equals(parts[0], "qemu", StringComparison.OrdinalIgnoreCase))
                guestType = ProxmoxGuestType.Qemu;
            else if (string.Equals(parts[0], "lxc", StringComparison.OrdinalIgnoreCase))
                guestType = ProxmoxGuestType.Lxc;
            else
                return false;

            return int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out vmId) && vmId > 0;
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
            else
                healthMessage = "Status: Healthy";

            var uiGuests = guests.Select(FormatGuestUiItem).ToList();

            var state = new ProxmoxNodeUiState
            {
                Connected = true,
                ControlsEnabled = true,
                TileIcon = (highCpu || highMem) ? IconAlert : IconOnline,
                TileStatus = $"{runningCount}/{totalCount} Running · CPU {Math.Round(node.CpuPercent).ToString(CultureInfo.InvariantCulture)}%",
                NodeTitle = $"Node: {node.NodeName} ({_host})",
                CpuAndLoad = $"CPU: {cpuText}%  |  Load: {node.LoadAverage1m.ToString("F2", CultureInfo.InvariantCulture)}",
                MemoryUsage = $"RAM: {usedGb.ToString("F1", CultureInfo.InvariantCulture)} / {totalGb.ToString("F1", CultureInfo.InvariantCulture)} GiB ({memPctText}%)",
                UptimeAndVersion = string.IsNullOrEmpty(node.PveVersion)
                    ? $"Uptime: {FormatUptime(node.UptimeSeconds)}"
                    : $"Uptime: {FormatUptime(node.UptimeSeconds)}  |  {ShortPveVersion(node.PveVersion)}",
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

        private static ProxmoxGuestUiItem FormatGuestUiItem(ProxmoxGuestInfo guest)
        {
            var statusLabel = guest.IsRunning ? "Running" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(guest.Status);
            var memUsedGb = BytesToGiB(guest.MemoryUsedBytes).ToString("F2", CultureInfo.InvariantCulture);
            var memMaxGb = BytesToGiB(guest.MemoryMaxBytes).ToString("F2", CultureInfo.InvariantCulture);

            return new ProxmoxGuestUiItem
            {
                GuestKey = guest.GuestKey,
                Name = guest.Name,
                DisplayLabel = $"[{guest.TypeBadge} {guest.VmId}] {guest.Name} ({statusLabel})",
                Subtitle = $"{guest.TypeBadge} {guest.VmId} · {statusLabel}",
                StatusLine = $"State: {statusLabel}  |  Type: {guest.TypeBadge} (ID {guest.VmId})",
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
