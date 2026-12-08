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
        public async Task ResolveNodeNameAsync_AutoDetectsFirstOnlineNodeAndSendsPveApiToken()
        {
            string capturedAuth = null;
            var handler = new MockHttpMessageHandler(req =>
            {
                capturedAuth = req.Headers.Authorization?.ToString();
                if (req.RequestUri.PathAndQuery == "/api2/json/nodes")
                {
                    return JsonResponse(@"{ ""data"": [
                        { ""node"": ""pve-offline"", ""status"": ""offline"" },
                        { ""node"": ""pve1"", ""status"": ""online"" }
                    ]}");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using (var client = new ProxmoxApiClient("192.168.1.10", 8006, ValidAuth, null, handler))
            {
                var node = await client.ResolveNodeNameAsync();
                Assert.Equal("pve1", node);
                Assert.Equal("PVEAPIToken crestron@pve!home=11111111-2222-3333-4444-555555555555", capturedAuth);
            }
        }

        [Fact]
        public async Task GetNodeStatusAndGuestsAsync_ParsesMetricsAndExcludesTemplates()
        {
            var handler = new MockHttpMessageHandler(req =>
            {
                switch (req.RequestUri.PathAndQuery)
                {
                    case "/api2/json/nodes/pve/status":
                        return JsonResponse(@"{ ""data"": {
                            ""cpu"": 0.184,
                            ""loadavg"": [""0.42"", ""0.35"", ""0.29""],
                            ""memory"": { ""used"": 17179869184, ""total"": 34359738368 },
                            ""uptime"": 90061,
                            ""pveversion"": ""pve-manager/8.2.4/faa83925c9641325""
                        }}");

                    case "/api2/json/nodes/pve/qemu":
                        return JsonResponse(@"{ ""data"": [
                            { ""vmid"": 100, ""name"": ""home-assistant"", ""status"": ""running"", ""cpu"": 0.05, ""mem"": 2147483648, ""maxmem"": 4294967296, ""uptime"": 7200 },
                            { ""vmid"": 9000, ""name"": ""ubuntu-template"", ""status"": ""stopped"", ""template"": 1 }
                        ]}");

                    case "/api2/json/nodes/pve/lxc":
                        return JsonResponse(@"{ ""data"": [
                            { ""vmid"": 201, ""name"": ""plex"", ""status"": ""stopped"", ""cpu"": 0.0, ""mem"": 0, ""maxmem"": 2147483648, ""uptime"": 0 }
                        ]}");

                    default:
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            });

            using (var client = new ProxmoxApiClient("192.168.1.10", 8006, ValidAuth, "pve", handler))
            {
                var status = await client.GetNodeStatusAsync();
                Assert.Equal("pve", status.NodeName);
                Assert.Equal(18.4, status.CpuPercent, 1);
                Assert.Equal(0.42, status.LoadAverage1m, 2);
                Assert.Equal(50.0, status.MemoryPercent, 1);
                Assert.Equal(90061, status.UptimeSeconds);

                var guests = await client.GetGuestsAsync();
                Assert.Equal(2, guests.Count);
                Assert.Equal("qemu:100", guests[0].GuestKey);
                Assert.True(guests[0].IsRunning);
                Assert.Equal("lxc:201", guests[1].GuestKey);
                Assert.False(guests[1].IsRunning);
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

            using (var client = new ProxmoxApiClient("192.168.1.10", 8006, ValidAuth, "pve", handler))
            {
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Qemu, 100, "start");
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Qemu, 100, "shutdown");
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, 201, "reboot");
                await client.ExecuteGuestActionAsync(ProxmoxGuestType.Lxc, 201, "stop");
                await client.ExecuteNodeCommandAsync("reboot");

                Assert.Contains("POST /api2/json/nodes/pve/qemu/100/status/start", calls);
                Assert.Contains("POST /api2/json/nodes/pve/qemu/100/status/shutdown", calls);
                Assert.Contains("POST /api2/json/nodes/pve/lxc/201/status/reboot", calls);
                Assert.Contains("POST /api2/json/nodes/pve/lxc/201/status/stop", calls);
                Assert.Contains("POST /api2/json/nodes/pve/status", calls);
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
