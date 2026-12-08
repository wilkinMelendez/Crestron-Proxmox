using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Extension_Proxmox_VE_IP.Models;
using Newtonsoft.Json.Linq;

namespace Extension_Proxmox_VE_IP.Protocol
{
    /// <summary>
    /// Local HTTPS REST API client for Proxmox VE (/api2/json/...) using API Token authentication.
    /// Supports both full Cluster mode (all nodes &amp; VMs/LXCs via /cluster/resources)
    /// and Single-Node mode (targeting a specific node name).
    /// </summary>
    public sealed class ProxmoxApiClient : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly Uri _baseUri;

        private ProxmoxAuthConfig _authConfig;
        private string _configuredNodeName;
        private bool _disposed;

        /// <summary>
        /// True when NodeName is blank, "*", or "all" — polls the entire Proxmox VE cluster.
        /// </summary>
        public bool IsClusterMode =>
            string.IsNullOrWhiteSpace(_configuredNodeName) ||
            string.Equals(_configuredNodeName, "*", StringComparison.Ordinal) ||
            string.Equals(_configuredNodeName, "all", StringComparison.OrdinalIgnoreCase);

        public string ConfiguredNodeName => _configuredNodeName;

        public ProxmoxApiClient(
            string host,
            int port = 8006,
            ProxmoxAuthConfig authConfig = null,
            string configuredNodeName = null,
            HttpMessageHandler messageHandler = null,
            TimeSpan? timeout = null)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("Host must be provided.", nameof(host));

            if (port <= 0 || port > 65535)
                port = 8006;

            _baseUri = new Uri($"https://{host.Trim()}:{port}/");
            _authConfig = authConfig ?? new ProxmoxAuthConfig();
            _configuredNodeName = string.IsNullOrWhiteSpace(configuredNodeName) ? string.Empty : configuredNodeName.Trim();

            if (messageHandler != null)
            {
                _httpClient = new HttpClient(messageHandler, disposeHandler: false);
                _ownsHttpClient = true;
            }
            else
            {
                var handler = new HttpClientHandler();
                if (_authConfig.IgnoreSslErrors)
                {
                    handler.ServerCertificateCustomValidationCallback = (_, __, ___, ____) => true;
                }
                _httpClient = new HttpClient(handler, disposeHandler: true);
                _ownsHttpClient = true;
            }

            _httpClient.Timeout = timeout ?? TimeSpan.FromSeconds(8);
        }

        public void UpdateAuth(ProxmoxAuthConfig authConfig)
        {
            _authConfig = authConfig ?? new ProxmoxAuthConfig();
        }

        public void SetConfiguredNodeName(string nodeName)
        {
            _configuredNodeName = string.IsNullOrWhiteSpace(nodeName) ? string.Empty : nodeName.Trim();
        }

        /// <summary>
        /// Polls the entire Proxmox cluster in a single call via GET /api2/json/cluster/resources.
        /// Aggregates node CPU/RAM across online nodes and returns all non-template VMs &amp; LXCs.
        /// </summary>
        public async Task<ProxmoxClusterSnapshot> GetClusterSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var data = await SendAsync(HttpMethod.Get, "/api2/json/cluster/resources", null, cancellationToken)
                .ConfigureAwait(false);

            return ParseClusterResources(data as JArray ?? new JArray());
        }

        /// <summary>
        /// Fetches CPU, memory, uptime, load average, and Proxmox VE version for a specific node.
        /// </summary>
        public async Task<ProxmoxNodeStatus> GetNodeStatusAsync(CancellationToken cancellationToken = default)
        {
            var node = await ResolveSingleNodeNameAsync(cancellationToken).ConfigureAwait(false);
            var data = await SendAsync(HttpMethod.Get, $"/api2/json/nodes/{Uri.EscapeDataString(node)}/status", null, cancellationToken)
                .ConfigureAwait(false);

            return ParseNodeStatus(node, data as JObject ?? new JObject());
        }

        /// <summary>
        /// Lists all non-template QEMU VMs and LXC containers on a specific node, sorted by VMID.
        /// </summary>
        public async Task<List<ProxmoxGuestInfo>> GetGuestsAsync(CancellationToken cancellationToken = default)
        {
            var node = await ResolveSingleNodeNameAsync(cancellationToken).ConfigureAwait(false);
            var escapedNode = Uri.EscapeDataString(node);

            var qemuTask = SendAsync(HttpMethod.Get, $"/api2/json/nodes/{escapedNode}/qemu", null, cancellationToken);
            var lxcTask = SendAsync(HttpMethod.Get, $"/api2/json/nodes/{escapedNode}/lxc", null, cancellationToken);

            await Task.WhenAll(qemuTask, lxcTask).ConfigureAwait(false);

            var guests = new List<ProxmoxGuestInfo>();
            guests.AddRange(ParseGuestList(qemuTask.Result as JArray, ProxmoxGuestType.Qemu, node));
            guests.AddRange(ParseGuestList(lxcTask.Result as JArray, ProxmoxGuestType.Lxc, node));

            return guests
                .Where(g => !g.IsTemplate)
                .OrderBy(g => g.VmId)
                .ToList();
        }

        /// <summary>
        /// Executes a power action (start, shutdown, reboot, stop) on a guest hosted on a specific node.
        /// If nodeName is empty, automatically resolves the hosting node (from cluster resources in Cluster mode).
        /// </summary>
        public async Task ExecuteGuestActionAsync(
            string nodeName,
            ProxmoxGuestType guestType,
            int vmId,
            string action,
            CancellationToken cancellationToken = default)
        {
            if (vmId <= 0)
                throw new ArgumentOutOfRangeException(nameof(vmId), "VMID must be positive.");

            var normalized = (action ?? string.Empty).Trim().ToLowerInvariant();
            if (normalized != "start" && normalized != "shutdown" && normalized != "reboot" && normalized != "stop")
                throw new ArgumentException($"Unsupported Proxmox guest action: {action}", nameof(action));

            var targetNode = (nodeName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(targetNode))
            {
                targetNode = await ResolveNodeForGuestAsync(guestType, vmId, cancellationToken).ConfigureAwait(false);
            }

            var typeSegment = guestType == ProxmoxGuestType.Qemu ? "qemu" : "lxc";
            var path = $"/api2/json/nodes/{Uri.EscapeDataString(targetNode)}/{typeSegment}/{vmId}/status/{normalized}";

            await SendAsync(HttpMethod.Post, path, null, cancellationToken).ConfigureAwait(false);
        }

        public Task ExecuteGuestActionAsync(ProxmoxGuestType guestType, int vmId, string action, CancellationToken cancellationToken = default) =>
            ExecuteGuestActionAsync(IsClusterMode ? string.Empty : _configuredNodeName, guestType, vmId, action, cancellationToken);

        /// <summary>
        /// Executes a node-level maintenance command ("reboot" or "shutdown").
        /// In Cluster mode, requires an explicit NodeName to avoid rebooting the wrong host.
        /// </summary>
        public async Task ExecuteNodeCommandAsync(string command, CancellationToken cancellationToken = default)
        {
            var normalized = (command ?? string.Empty).Trim().ToLowerInvariant();
            if (normalized != "reboot" && normalized != "shutdown")
                throw new ArgumentException($"Unsupported Proxmox node command: {command}", nameof(command));

            if (IsClusterMode)
                throw new InvalidOperationException("Node reboot/shutdown is disabled in Cluster mode. Configure a specific NodeName to reboot or shut down a host.");

            var node = _configuredNodeName;
            var path = $"/api2/json/nodes/{Uri.EscapeDataString(node)}/status";
            var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("command", normalized)
            });

            await SendAsync(HttpMethod.Post, path, content, cancellationToken).ConfigureAwait(false);
        }

        private async Task<string> ResolveSingleNodeNameAsync(CancellationToken cancellationToken)
        {
            if (!IsClusterMode)
                return _configuredNodeName;

            var data = await SendAsync(HttpMethod.Get, "/api2/json/nodes", null, cancellationToken).ConfigureAwait(false);
            var nodes = data as JArray;
            if (nodes == null || nodes.Count == 0)
                throw new InvalidOperationException("No Proxmox VE nodes were returned by /api2/json/nodes.");

            var onlineNode = nodes
                .OfType<JObject>()
                .FirstOrDefault(n => string.Equals(n.Value<string>("status"), "online", StringComparison.OrdinalIgnoreCase))
                ?? nodes.OfType<JObject>().First();

            var name = onlineNode.Value<string>("node");
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("Proxmox node entry is missing the 'node' field.");

            return name;
        }

        private async Task<string> ResolveNodeForGuestAsync(ProxmoxGuestType guestType, int vmId, CancellationToken cancellationToken)
        {
            if (!IsClusterMode)
                return _configuredNodeName;

            var snapshot = await GetClusterSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var match = snapshot.Guests.FirstOrDefault(g => g.Type == guestType && g.VmId == vmId);
            if (match == null || string.IsNullOrWhiteSpace(match.NodeName))
                throw new InvalidOperationException($"Could not locate {guestType} {vmId} on any node in the Proxmox cluster.");

            return match.NodeName;
        }

        private async Task<JToken> SendAsync(HttpMethod method, string relativeUri, HttpContent content, CancellationToken cancellationToken)
        {
            if (!_authConfig.IsValid)
                throw new InvalidOperationException("Proxmox API Token ID and Secret must be configured.");

            var uri = new Uri(_baseUri, relativeUri);
            using (var request = new HttpRequestMessage(method, uri))
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Authorization = new AuthenticationHeaderValue("PVEAPIToken", _authConfig.BuildAuthorizationParameter());

                if (content != null)
                {
                    request.Content = content;
                }

                using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(body))
                        return new JObject();

                    var root = JObject.Parse(body);
                    return root["data"] ?? root;
                }
            }
        }

        public static ProxmoxClusterSnapshot ParseClusterResources(JArray resources)
        {
            var snapshot = new ProxmoxClusterSnapshot();
            var guests = new List<ProxmoxGuestInfo>();

            int totalNodes = 0;
            int onlineNodes = 0;
            double weightedCpuSum = 0.0;
            double totalCores = 0.0;
            long totalMemUsed = 0;
            long totalMemMax = 0;
            long maxUptime = 0;
            var onlineNodeNames = new List<string>();

            foreach (var item in resources.OfType<JObject>())
            {
                var type = item.Value<string>("type") ?? string.Empty;
                var nodeName = item.Value<string>("node") ?? string.Empty;

                if (string.Equals(type, "node", StringComparison.OrdinalIgnoreCase))
                {
                    totalNodes++;
                    var isOnline = string.Equals(item.Value<string>("status"), "online", StringComparison.OrdinalIgnoreCase);
                    if (isOnline)
                    {
                        onlineNodes++;
                        if (!string.IsNullOrWhiteSpace(nodeName))
                            onlineNodeNames.Add(nodeName);

                        var cpu = item.Value<double?>("cpu") ?? 0.0;
                        var maxCpu = item.Value<double?>("maxcpu") ?? 1.0;
                        if (maxCpu <= 0) maxCpu = 1.0;

                        weightedCpuSum += cpu * maxCpu;
                        totalCores += maxCpu;
                        totalMemUsed += item.Value<long?>("mem") ?? 0;
                        totalMemMax += item.Value<long?>("maxmem") ?? 0;

                        var uptime = item.Value<long?>("uptime") ?? 0;
                        if (uptime > maxUptime)
                            maxUptime = uptime;
                    }
                }
                else if (string.Equals(type, "qemu", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(type, "lxc", StringComparison.OrdinalIgnoreCase))
                {
                    var guestType = string.Equals(type, "qemu", StringComparison.OrdinalIgnoreCase)
                        ? ProxmoxGuestType.Qemu
                        : ProxmoxGuestType.Lxc;

                    var vmId = item.Value<int?>("vmid") ?? 0;
                    if (vmId <= 0)
                        continue;

                    var isTemplate = (item.Value<int?>("template") ?? 0) == 1;
                    if (isTemplate)
                        continue;

                    var name = item.Value<string>("name");
                    if (string.IsNullOrWhiteSpace(name))
                        name = $"{(guestType == ProxmoxGuestType.Qemu ? "VM" : "CT")} {vmId}";

                    guests.Add(new ProxmoxGuestInfo
                    {
                        NodeName = nodeName,
                        Type = guestType,
                        VmId = vmId,
                        Name = name,
                        Status = item.Value<string>("status") ?? "unknown",
                        CpuPercent = (item.Value<double?>("cpu") ?? 0.0) * 100.0,
                        MemoryUsedBytes = item.Value<long?>("mem") ?? 0,
                        MemoryMaxBytes = item.Value<long?>("maxmem") ?? 0,
                        UptimeSeconds = item.Value<long?>("uptime") ?? 0,
                        IsTemplate = false
                    });
                }
            }

            snapshot.Summary = new ProxmoxNodeStatus
            {
                IsClusterMode = true,
                NodeName = onlineNodeNames.Count == 1 ? onlineNodeNames[0] : "Cluster",
                OnlineNodesCount = onlineNodes,
                TotalNodesCount = totalNodes,
                CpuPercent = totalCores > 0 ? (weightedCpuSum / totalCores) * 100.0 : 0.0,
                MemoryUsedBytes = totalMemUsed,
                MemoryTotalBytes = totalMemMax,
                UptimeSeconds = maxUptime
            };

            snapshot.Guests = guests.OrderBy(g => g.VmId).ToList();
            return snapshot;
        }

        public static ProxmoxNodeStatus ParseNodeStatus(string nodeName, JObject data)
        {
            var status = new ProxmoxNodeStatus
            {
                IsClusterMode = false,
                NodeName = nodeName,
                OnlineNodesCount = 1,
                TotalNodesCount = 1,
                CpuPercent = (data.Value<double?>("cpu") ?? 0.0) * 100.0,
                UptimeSeconds = data.Value<long?>("uptime") ?? 0,
                PveVersion = data.Value<string>("pveversion") ?? string.Empty
            };

            var memory = data["memory"] as JObject;
            if (memory != null)
            {
                status.MemoryUsedBytes = memory.Value<long?>("used") ?? 0;
                status.MemoryTotalBytes = memory.Value<long?>("total") ?? 0;
            }

            var loadAvg = data["loadavg"] as JArray;
            if (loadAvg != null && loadAvg.Count > 0)
            {
                if (double.TryParse(loadAvg[0]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var load1m))
                {
                    status.LoadAverage1m = load1m;
                }
            }

            return status;
        }

        public static List<ProxmoxGuestInfo> ParseGuestList(JArray array, ProxmoxGuestType guestType, string nodeName = "")
        {
            var result = new List<ProxmoxGuestInfo>();
            if (array == null)
                return result;

            foreach (var item in array.OfType<JObject>())
            {
                var vmId = item.Value<int?>("vmid") ?? 0;
                if (vmId <= 0)
                    continue;

                var name = item.Value<string>("name");
                if (string.IsNullOrWhiteSpace(name))
                    name = $"{(guestType == ProxmoxGuestType.Qemu ? "VM" : "CT")} {vmId}";

                result.Add(new ProxmoxGuestInfo
                {
                    NodeName = nodeName ?? string.Empty,
                    Type = guestType,
                    VmId = vmId,
                    Name = name,
                    Status = item.Value<string>("status") ?? "unknown",
                    CpuPercent = (item.Value<double?>("cpu") ?? 0.0) * 100.0,
                    MemoryUsedBytes = item.Value<long?>("mem") ?? 0,
                    MemoryMaxBytes = item.Value<long?>("maxmem") ?? 0,
                    UptimeSeconds = item.Value<long?>("uptime") ?? 0,
                    IsTemplate = (item.Value<int?>("template") ?? 0) == 1
                });
            }

            return result;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }
    }
}
