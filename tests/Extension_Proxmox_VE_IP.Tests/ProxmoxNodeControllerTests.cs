using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Extension_Proxmox_VE_IP.Protocol;
using Xunit;
using static Extension_Proxmox_VE_IP.Tests.ProxmoxApiClientTests;

namespace Extension_Proxmox_VE_IP.Tests
{
    public class ProxmoxNodeControllerTests
    {
        [Fact]
        public async Task ClusterModeLifecycle_ShowsGuestsFromMultipleNodesAndRoutesActionsAcrossNodes()
        {
            string vm108Status = "stopped";
            var postCalls = new List<string>();

            var handler = new MockHttpMessageHandler(req =>
            {
                var pq = req.RequestUri.PathAndQuery;
                if (req.Method == HttpMethod.Post)
                {
                    postCalls.Add(pq);
                    if (pq == "/api2/json/nodes/pve02/qemu/108/status/start")
                        vm108Status = "running";
                    return JsonResponse(@"{ ""data"": ""UPID:ok"" }");
                }

                if (pq == "/api2/json/cluster/resources")
                {
                    return JsonResponse($@"{{ ""data"": [
                        {{ ""type"": ""node"", ""node"": ""pve01"", ""status"": ""offline"", ""cpu"": 0, ""maxcpu"": 8, ""mem"": 0, ""maxmem"": 17179869184, ""uptime"": 0 }},
                        {{ ""type"": ""node"", ""node"": ""pve02"", ""status"": ""online"", ""cpu"": 0.10, ""maxcpu"": 20, ""mem"": 17179869184, ""maxmem"": 34359738368, ""uptime"": 864000 }},
                        {{ ""type"": ""node"", ""node"": ""pve03"", ""status"": ""online"", ""cpu"": 0.20, ""maxcpu"": 20, ""mem"": 17179869184, ""maxmem"": 34359738368, ""uptime"": 432000 }},
                        {{ ""type"": ""qemu"", ""node"": ""pve02"", ""vmid"": 108, ""name"": ""W11"", ""status"": ""{vm108Status}"", ""cpu"": 0.05, ""mem"": 4294967296, ""maxmem"": 8589934592, ""uptime"": 3600 }},
                        {{ ""type"": ""qemu"", ""node"": ""pve02"", ""vmid"": 110, ""name"": ""Claude"", ""status"": ""running"", ""cpu"": 0.02, ""mem"": 2147483648, ""maxmem"": 4294967296, ""uptime"": 7200 }},
                        {{ ""type"": ""lxc"", ""node"": ""pve03"", ""vmid"": 104, ""name"": ""plex"", ""status"": ""running"", ""cpu"": 0.03, ""mem"": 1073741824, ""maxmem"": 2147483648, ""uptime"": 7200 }}
                    ]}}");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using (var ctrl = new ProxmoxNodeController(handler))
            {
                ctrl.Initialize("192.168.1.3", 8006);
                ctrl.ApplyUserAttribute("ApiTokenId", "crestron@pve!home");
                ctrl.ApplyUserAttribute("ApiTokenSecret", "secret-uuid");
                // Blank NodeName -> Cluster Mode

                await ctrl.PollOnceAsync();

                Assert.True(ctrl.CurrentState.Connected);
                Assert.Equal("Proxmox Cluster (2/3 Nodes Online)", ctrl.CurrentState.NodeTitle);
                Assert.Equal("2/3 Running · CPU 15%", ctrl.CurrentState.TileStatus);
                Assert.Equal("Warning: 2/3 Cluster Nodes Online", ctrl.CurrentState.HealthMessage);
                Assert.Equal(3, ctrl.CurrentState.Guests.Count);
                Assert.Equal("[LXC 104 · pve03] plex (Running)", ctrl.CurrentState.Guests[0].DisplayLabel);
                Assert.Equal("[VM 108 · pve02] W11 (Stopped)", ctrl.CurrentState.Guests[1].DisplayLabel);
                Assert.Equal("[VM 110 · pve02] Claude (Running)", ctrl.CurrentState.Guests[2].DisplayLabel);

                // Starting VM 108 by GuestKey routes directly to pve02!
                await ctrl.ExecuteGuestActionByKeyAsync("pve02:qemu:108", "start");

                Assert.Contains("/api2/json/nodes/pve02/qemu/108/status/start", postCalls);
                Assert.Equal("3/3 Running · CPU 15%", ctrl.CurrentState.TileStatus);
                Assert.Equal("[VM 108 · pve02] W11 (Running)", ctrl.CurrentState.Guests[1].DisplayLabel);
            }
        }

        [Fact]
        public async Task SingleNodeLifecycle_UpdatesUiFormatsGuestsAndFiresHealthEvents()
        {
            double cpuFraction = 0.15;
            long memUsed = 8L * 1024 * 1024 * 1024;
            long memTotal = 32L * 1024 * 1024 * 1024;
            bool offline = false;
            string vm100Status = "stopped";

            var handler = new MockHttpMessageHandler(req =>
            {
                if (offline)
                    throw new HttpRequestException("Connection refused");

                var pq = req.RequestUri.PathAndQuery;
                if (pq == "/api2/json/nodes/pve03/status")
                {
                    return JsonResponse($@"{{ ""data"": {{
                        ""cpu"": {cpuFraction.ToString(CultureInfo.InvariantCulture)},
                        ""loadavg"": [""0.50""],
                        ""memory"": {{ ""used"": {memUsed}, ""total"": {memTotal} }},
                        ""uptime"": 90060,
                        ""pveversion"": ""pve-manager/9.3.1/abc""
                    }}}}");
                }
                if (pq == "/api2/json/nodes/pve03/qemu")
                {
                    return JsonResponse($@"{{ ""data"": [
                        {{ ""vmid"": 100, ""name"": ""HomeAssistant"", ""status"": ""{vm100Status}"", ""cpu"": 0.12, ""mem"": 2147483648, ""maxmem"": 4294967296, ""uptime"": 3600 }}
                    ]}}");
                }
                if (pq == "/api2/json/nodes/pve03/lxc")
                {
                    return JsonResponse(@"{ ""data"": [
                        { ""vmid"": 201, ""name"": ""PiHole"", ""status"": ""running"", ""cpu"": 0.02, ""mem"": 268435456, ""maxmem"": 536870912, ""uptime"": 7200 }
                    ]}");
                }
                if (pq == "/api2/json/nodes/pve03/qemu/100/status/start")
                {
                    vm100Status = "running";
                    return JsonResponse(@"{ ""data"": ""UPID:ok"" }");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using (var ctrl = new ProxmoxNodeController(handler))
            {
                int onlineEvents = 0, offlineEvents = 0, highCpuEvents = 0, highMemEvents = 0;
                ctrl.NodeOnline += (_, __) => onlineEvents++;
                ctrl.NodeOffline += (_, __) => offlineEvents++;
                ctrl.HighCpuDetected += (_, __) => highCpuEvents++;
                ctrl.HighMemoryDetected += (_, __) => highMemEvents++;

                ctrl.Initialize("192.168.1.3", 8006);
                ctrl.ApplyUserAttribute("ApiTokenId", "crestron@pve!home");
                ctrl.ApplyUserAttribute("ApiTokenSecret", "secret-uuid");
                ctrl.ApplyUserAttribute("NodeName", "pve03");
                ctrl.ApplyUserAttribute("CpuAlertThresholdPercent", "80");
                ctrl.ApplyUserAttribute("MemoryAlertThresholdPercent", "80");

                await ctrl.PollOnceAsync();
                Assert.True(ctrl.CurrentState.Connected);
                Assert.Equal("1/2 Running · CPU 15%", ctrl.CurrentState.TileStatus);
                Assert.Equal("[VM 100] HomeAssistant (Stopped)", ctrl.CurrentState.Guests[0].DisplayLabel);
                Assert.Equal(0, onlineEvents);

                await ctrl.ExecuteGuestActionByKeyAsync("pve03:qemu:100", "start");
                Assert.Equal("2/2 Running · CPU 15%", ctrl.CurrentState.TileStatus);

                cpuFraction = 0.92;
                memUsed = 30L * 1024 * 1024 * 1024;
                await ctrl.PollOnceAsync();
                Assert.Equal(ProxmoxNodeController.IconAlert, ctrl.CurrentState.TileIcon);
                Assert.Equal(1, highCpuEvents);
                Assert.Equal(1, highMemEvents);

                offline = true;
                await ctrl.PollOnceAsync();
                Assert.False(ctrl.CurrentState.Connected);
                Assert.Equal(1, offlineEvents);

                offline = false;
                await ctrl.PollOnceAsync();
                Assert.True(ctrl.CurrentState.Connected);
                Assert.Equal(1, onlineEvents);
            }
        }
    }
}
