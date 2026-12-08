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
        public async Task ControllerLifecycle_UpdatesUiFormatsGuestsAndFiresHealthEvents()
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
                if (pq == "/api2/json/nodes/pve/status")
                {
                    return JsonResponse($@"{{ ""data"": {{
                        ""cpu"": {cpuFraction.ToString(System.Globalization.CultureInfo.InvariantCulture)},
                        ""loadavg"": [""0.50""],
                        ""memory"": {{ ""used"": {memUsed}, ""total"": {memTotal} }},
                        ""uptime"": 90060,
                        ""pveversion"": ""pve-manager/8.2.4/abc""
                    }}}}");
                }
                if (pq == "/api2/json/nodes/pve/qemu")
                {
                    return JsonResponse($@"{{ ""data"": [
                        {{ ""vmid"": 100, ""name"": ""HomeAssistant"", ""status"": ""{vm100Status}"", ""cpu"": 0.12, ""mem"": 2147483648, ""maxmem"": 4294967296, ""uptime"": 3600 }}
                    ]}}");
                }
                if (pq == "/api2/json/nodes/pve/lxc")
                {
                    return JsonResponse(@"{ ""data"": [
                        { ""vmid"": 201, ""name"": ""PiHole"", ""status"": ""running"", ""cpu"": 0.02, ""mem"": 268435456, ""maxmem"": 536870912, ""uptime"": 7200 }
                    ]}");
                }
                if (pq == "/api2/json/nodes/pve/qemu/100/status/start")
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

                ctrl.Initialize("192.168.1.10", 8006);
                ctrl.ApplyUserAttribute("ApiTokenId", "crestron@pve!home");
                ctrl.ApplyUserAttribute("ApiTokenSecret", "secret-uuid");
                ctrl.ApplyUserAttribute("NodeName", "pve");
                ctrl.ApplyUserAttribute("CpuAlertThresholdPercent", "80");
                ctrl.ApplyUserAttribute("MemoryAlertThresholdPercent", "80");

                // Initial poll
                await ctrl.PollOnceAsync();
                Assert.True(ctrl.CurrentState.Connected);
                Assert.Equal("1/2 Running · CPU 15%", ctrl.CurrentState.TileStatus);
                Assert.Equal(ProxmoxNodeController.IconOnline, ctrl.CurrentState.TileIcon);
                Assert.Equal(2, ctrl.CurrentState.Guests.Count);
                Assert.Equal("[VM 100] HomeAssistant (Stopped)", ctrl.CurrentState.Guests[0].DisplayLabel);
                Assert.Equal("[LXC 201] PiHole (Running)", ctrl.CurrentState.Guests[1].DisplayLabel);
                Assert.Equal(0, onlineEvents);

                // Start VM 100 by GuestKey
                await ctrl.ExecuteGuestActionByKeyAsync("qemu:100", "start");
                Assert.Equal("2/2 Running · CPU 15%", ctrl.CurrentState.TileStatus);
                Assert.Equal("[VM 100] HomeAssistant (Running)", ctrl.CurrentState.Guests[0].DisplayLabel);

                // Spike CPU and RAM -> alert icon & events
                cpuFraction = 0.92;
                memUsed = 30L * 1024 * 1024 * 1024;
                await ctrl.PollOnceAsync();
                Assert.Equal(ProxmoxNodeController.IconAlert, ctrl.CurrentState.TileIcon);
                Assert.Equal(1, highCpuEvents);
                Assert.Equal(1, highMemEvents);

                // Node goes offline -> fires NodeOffline
                offline = true;
                await ctrl.PollOnceAsync();
                Assert.False(ctrl.CurrentState.Connected);
                Assert.Equal("Offline", ctrl.CurrentState.TileStatus);
                Assert.Equal(1, offlineEvents);

                // Node recovers -> fires NodeOnline
                offline = false;
                await ctrl.PollOnceAsync();
                Assert.True(ctrl.CurrentState.Connected);
                Assert.Equal(1, onlineEvents);
            }
        }
    }
}
