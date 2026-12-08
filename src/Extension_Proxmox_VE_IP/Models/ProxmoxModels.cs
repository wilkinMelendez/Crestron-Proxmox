using System;
using System.Collections.Generic;

namespace Extension_Proxmox_VE_IP.Models
{
    public enum ProxmoxGuestType
    {
        Qemu = 0,
        Lxc = 1
    }

    public sealed class ProxmoxAuthConfig
    {
        public string ApiTokenId { get; set; } = string.Empty;
        public string ApiTokenSecret { get; set; } = string.Empty;
        public bool IgnoreSslErrors { get; set; } = true;

        public bool IsValid =>
            !string.IsNullOrWhiteSpace(ApiTokenId) &&
            !string.IsNullOrWhiteSpace(ApiTokenSecret);

        public string BuildAuthorizationParameter() =>
            $"{ApiTokenId.Trim()}={ApiTokenSecret.Trim()}";
    }

    public sealed class ProxmoxNodeStatus
    {
        public bool IsClusterMode { get; set; }
        public string NodeName { get; set; } = string.Empty;
        public int OnlineNodesCount { get; set; } = 1;
        public int TotalNodesCount { get; set; } = 1;
        public double CpuPercent { get; set; }
        public double? LoadAverage1m { get; set; }
        public long MemoryUsedBytes { get; set; }
        public long MemoryTotalBytes { get; set; }
        public double MemoryPercent => MemoryTotalBytes > 0 ? (MemoryUsedBytes * 100.0) / MemoryTotalBytes : 0.0;
        public long UptimeSeconds { get; set; }
        public string PveVersion { get; set; } = string.Empty;
    }

    public sealed class ProxmoxGuestInfo
    {
        public string NodeName { get; set; } = string.Empty;
        public ProxmoxGuestType Type { get; set; }
        public int VmId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Status { get; set; } = "unknown";
        public double CpuPercent { get; set; }
        public long MemoryUsedBytes { get; set; }
        public long MemoryMaxBytes { get; set; }
        public long UptimeSeconds { get; set; }
        public bool IsTemplate { get; set; }

        public bool IsRunning => string.Equals(Status, "running", StringComparison.OrdinalIgnoreCase);
        public string TypeKey => Type == ProxmoxGuestType.Qemu ? "qemu" : "lxc";
        public string TypeBadge => Type == ProxmoxGuestType.Qemu ? "VM" : "LXC";
        public string GuestKey => string.IsNullOrEmpty(NodeName) ? $"{TypeKey}:{VmId}" : $"{NodeName}:{TypeKey}:{VmId}";
    }

    public sealed class ProxmoxClusterSnapshot
    {
        public ProxmoxNodeStatus Summary { get; set; } = new ProxmoxNodeStatus();
        public List<ProxmoxGuestInfo> Guests { get; set; } = new List<ProxmoxGuestInfo>();
    }

    public sealed class ProxmoxGuestUiItem
    {
        public string GuestKey { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string DisplayLabel { get; set; } = string.Empty;
        public string Subtitle { get; set; } = string.Empty;
        public string StatusLine { get; set; } = string.Empty;
        public string ResourcesLine { get; set; } = string.Empty;
        public string UptimeLine { get; set; } = string.Empty;
    }

    public sealed class ProxmoxNodeUiState
    {
        public bool Connected { get; set; }
        public bool ControlsEnabled { get; set; }
        public string TileIcon { get; set; } = "icAlertRegular";
        public string TileStatus { get; set; } = "Offline";
        public string NodeTitle { get; set; } = "Proxmox VE";
        public string CpuAndLoad { get; set; } = "CPU: --%  |  Load: --";
        public string MemoryUsage { get; set; } = "RAM: -- / -- GiB (--%)";
        public string UptimeAndVersion { get; set; } = "Uptime: --";
        public string GuestsSummary { get; set; } = "Guests: --";
        public string HealthMessage { get; set; } = "Status: Waiting for connection";
        public List<ProxmoxGuestUiItem> Guests { get; set; } = new List<ProxmoxGuestUiItem>();
    }
}
