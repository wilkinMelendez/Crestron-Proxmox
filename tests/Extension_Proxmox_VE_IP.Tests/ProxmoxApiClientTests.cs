using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Extension_Proxmox_VE_IP.Models;
using Extension_Proxmox_VE_IP.Protocol;
using Xunit;

namespace Extension_Proxmox_VE_IP.Tests
{
    public class ProxmoxApiClientTests
    {
        private static ProxmoxAuthConfig ValidAuth => new ProxmoxAuthConfig
        {
            ApiTokenId = "crestron@pve!home",
            ApiTokenSecret = "11111111-2222-3333-4444-555555555555"
        };

        [Fact]
        public async Task GetClusterSnapshotAsync_AggregatesOnlineNodesAndListsAllClusterGuests()
        {
            string capturedAuth = null;
            var handler = new MockHttpMessageHandler(req =>
            {
                capturedAuth = req.Headers.Authorization?.ToString();
                if (req.RequestUri.PathAndQuery == "/api2/json/cluster/resources")
                {
                    return JsonResponse(@"{ ""data"": [
                        { ""type"": ""node"", ""node"": ""pve01"", ""status"": ""offline"", ""cpu"": 0, ""maxcpu"": 8, ""mem"": 0, ""maxmem"": 17179869184, ""uptime"": 0 },
                        { ""type"": ""node"", ""node"": ""pve02"", ""status"": ""online"", ""cpu"": 0.10, ""maxcpu"": 20, ""mem"": 17179869184, ""maxmem"": 34359738368, ""uptime"": 864000 },
                        { ""type"": ""node"", ""node"": ""pve03"", ""status"": ""online"", ""cpu"": 0.30, ""maxcpu"": 20, ""mem"": 17179869184, ""maxmem"": 34359738368, ""uptime"": 432000 },
                        { ""type"": ""qemu"", ""node"": ""pve02"", ""vmid"": 108, ""name"": ""W11"", ""status"": ""running"", ""cpu"": 0.04, ""mem"": 4294967296, ""maxmem"": 8589934592, ""uptime"": 3600 },
                        { ""type"": ""qemu"", ""node"": ""pve02"", ""vmid"": 110, ""name"": ""Claude"", ""status"": ""stopped"", ""cpu"": 0.0, ""mem"": 0, ""maxmem"": 4294967296, ""uptime"": 0 },
                        { ""type"": ""qemu"", ""node"": ""pve03"", ""vmid"": 100, ""name"": ""Docker-A"", ""status"": ""running"", ""cpu"": 0.08, ""mem"": 2147483648, ""maxmem"": 4294967296, ""uptime"": 7200 },
                        { ""type"": ""lxc"", ""node"": ""pve03"", ""vmid"": 104, ""name"": ""plex"", ""status"": ""running"", ""cpu"": 0.02, ""mem"": 1073741824, ""maxmem"": 2147483648, ""uptime"": 7200 },
                        { ""type"": ""qemu"", ""node"": ""pve03"", ""vmid"": 9000, ""name"": ""template-vm"", ""status"": ""stopped"", ""template"": 1 }
                    ]}");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using (var client = new ProxmoxApiClient("192.168.1.3", 8006, ValidAuth, null, handler))
            {
                Assert.True(client.IsClusterMode);

                var snapshot = await client.GetClusterSnapshotAsync();

                Assert.Equal("PVEAPIToken crestron@pve!home=11111111-2222-3333-4444-555555555555", capturedAuth);
                Assert.True(snapshot.Summary.IsClusterMode);
                Assert.Equal(2, snapshot.Summary.OnlineNodesCount);
                Assert.Equal(3, snapshot.Summary.TotalNodesCount);
                // Weighted CPU: (0.10*20 + 0.30*20) / 40 = 20.0%
                Assert.Equal(20.0, snapshot.Summary.CpuPercent, 1);
                Assert.Equal(50.0, snapshot.Summary.MemoryPercent, 1);

                Assert.Equal(4, snapshot.Guests.Count);
                Assert.Equal("pve03:qemu:100", snapshot.Guests[0].GuestKey);
                Assert.Equal("pve03:lxc:104", snapshot.Guests[1].GuestKey);
                Assert.Equal("pve02:qemu:108", snapshot.Guests[2].GuestKey);
                Assert.Equal("pve02:qemu:110", snapshot.Guests[3].GuestKey);
            }
        }

        [Fact]
        public async Task ClusterMode_ExecuteGuestActionByVmIdOnly_AutoResolvesHostingNode()
        {
            var calls = new List<string>();
            var handler = new MockHttpMessageHandler(req =>
            {
                calls.Add($"{req.Method} {req.RequestUri.PathAndQuery}");
                if (req.RequestUri.PathAndQuery == "/api2/json/cluster/resources")
                {
                    return JsonResponse(@"{ ""data"": [
                        { ""type"": ""qemu"", ""node"": ""pve02"", ""vmid"": 108, ""name"": ""W11"", ""status"": ""stopped"" },
                        { ""type"": ""lxc"", ""node"": ""pve03"", ""vmid"": 104, ""name"": ""plex"", ""status"": ""running"" }
                    ]}");
                }
                return JsonResponse(@"{ ""data"": ""UPID:ok"" }");
            });

            using (var client = new ProxmoxApiClient("192.168.1.3", 8006, ValidAuth, "*", handler))
            {
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Qemu, 108, "start");
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, 104, "reboot");

                Assert.Contains("POST /api2/json/nodes/pve02/qemu/108/status/start", calls);
                Assert.Contains("POST /api2/json/nodes/pve03/lxc/104/status/reboot", calls);
            }
        }

        [Fact]
        public async Task SingleNodeMode_GetNodeStatusAndGuestsAsync_ParsesMetricsAndExcludesTemplates()
        {
            var handler = new MockHttpMessageHandler(req =>
            {
                switch (req.RequestUri.PathAndQuery)
                {
                    case "/api2/json/nodes/pve02/status":
                        return JsonResponse(@"{ ""data"": {
                            ""cpu"": 0.184,
                            ""loadavg"": [""0.42"", ""0.35"", ""0.29""],
                            ""memory"": { ""used"": 17179869184, ""total"": 34359738368 },
                            ""uptime"": 90061,
                            ""pveversion"": ""pve-manager/9.3.1/faa83925c9641325""
                        }}");

                    case "/api2/json/nodes/pve02/qemu":
                        return JsonResponse(@"{ ""data"": [
                            { ""vmid"": 108, ""name"": ""W11"", ""status"": ""running"", ""cpu"": 0.05, ""mem"": 2147483648, ""maxmem"": 4294967296, ""uptime"": 7200 },
                            { ""vmid"": 9000, ""name"": ""ubuntu-template"", ""status"": ""stopped"", ""template"": 1 }
                        ]}");

                    case "/api2/json/nodes/pve02/lxc":
                        return JsonResponse(@"{ ""data"": [] }");

                    default:
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            });

            using (var client = new ProxmoxApiClient("192.168.1.3", 8006, ValidAuth, "pve02", handler))
            {
                Assert.False(client.IsClusterMode);

                var status = await client.GetNodeStatusAsync();
                Assert.Equal("pve02", status.NodeName);
                Assert.Equal(18.4, status.CpuPercent, 1);
                Assert.Equal(0.42, status.LoadAverage1m.Value, 2);
                Assert.Equal(50.0, status.MemoryPercent, 1);

                var guests = await client.GetGuestsAsync();
                Assert.Single(guests);
                Assert.Equal("pve02:qemu:108", guests[0].GuestKey);
            }
        }

        [Fact]
        public async Task ExecuteGuestAndNodeActions_PostsToExpectedProxmoxEndpoints()
        {
            var calls = new List<string>();
            var handler = new MockHttpMessageHandler(req =>
            {
                calls.Add($"{req.Method} {req.RequestUri.PathAndQuery}");
                return JsonResponse(@"{ ""data"": ""UPID:pve:00001234"" }");
            });

            using (var client = new ProxmoxApiClient("192.168.1.10", 8006, ValidAuth, "pve03", handler))
            {
                await client.ExecuteGuestActionAsync("pve02", ProxmoxGuestType.Qemu, 108, "start");
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Qemu, 100, "shutdown");
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, 201, "reboot");
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, 201, "stop");
                await client.ExecuteNodeCommandAsync("reboot");

                Assert.Contains("POST /api2/json/nodes/pve02/qemu/108/status/start", calls);
                Assert.Contains("POST /api2/json/nodes/pve03/qemu/100/status/shutdown", calls);
                Assert.Contains("POST /api2/json/nodes/pve03/lxc/201/status/reboot", calls);
                Assert.Contains("POST /api2/json/nodes/pve03/lxc/201/status/stop", calls);
                Assert.Contains("POST /api2/json/nodes/pve03/status", calls);
            }
        }

        internal static HttpResponseMessage JsonResponse(string json)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }

        internal sealed class MockHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

            public MockHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return Task.FromResult(_responder(request));
            }
        }
    }
}
