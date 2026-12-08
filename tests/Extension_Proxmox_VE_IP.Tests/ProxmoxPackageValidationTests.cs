using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using Extension_Proxmox_VE_IP.Protocol;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Extension_Proxmox_VE_IP.Tests
{
    public class ProxmoxPackageValidationTests
    {
        private static string RepoRoot
        {
            get
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Extension_Proxmox_VE_IP", "Extension_Proxmox_VE_IP.csproj")))
                {
                    dir = dir.Parent;
                }
                Assert.NotNull(dir);
                return dir.FullName;
            }
        }

        private static string DriverDir => Path.Combine(RepoRoot, "src", "Extension_Proxmox_VE_IP");

        [Fact]
        public void UiDefinitionAndTranslations_MustBeUtf8WithoutBom()
        {
            var files = new[]
            {
                Path.Combine(DriverDir, "IncludeInPkg", "UiDefinitions", "ProxmoxNodeUi.xml"),
                Path.Combine(DriverDir, "IncludeInPkg", "Translations", "en-US.json"),
                Path.Combine(DriverDir, "IncludeInPkg", "Translations", "es-ES.json")
            };

            foreach (var file in files)
            {
                Assert.True(File.Exists(file), $"Missing required file: {file}");
                var bytes = File.ReadAllBytes(file);
                var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                Assert.False(hasBom, $"Crestron Home requires UTF-8 WITHOUT BOM for: {Path.GetFileName(file)}");
            }
        }

        [Fact]
        public void AllTranslationKeysInUiAndEvents_ExistInAllTranslationFiles()
        {
            var uiXml = File.ReadAllText(Path.Combine(DriverDir, "IncludeInPkg", "UiDefinitions", "ProxmoxNodeUi.xml"));
            var keys = Regex.Matches(uiXml, @"""\^([A-Za-z0-9_]+)""")
                .Cast<Match>()
                .Select(m => m.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);

            var driverSource = File.ReadAllText(Path.Combine(DriverDir, "ProxmoxNodeDriver.cs"));
            foreach (Match match in Regex.Matches(driverSource, @"\[ProgrammableEvent\(""\^([A-Za-z0-9_]+)""\)\]"))
            {
                keys.Add(match.Groups[1].Value);
            }

            Assert.NotEmpty(keys);

            var translationFiles = Directory.GetFiles(Path.Combine(DriverDir, "IncludeInPkg", "Translations"), "*.json");
            Assert.True(translationFiles.Length >= 2);

            foreach (var file in translationFiles)
            {
                var dict = JObject.Parse(File.ReadAllText(file));
                foreach (var key in keys)
                {
                    Assert.True(dict.ContainsKey(key), $"Missing translation key '{key}' in {Path.GetFileName(file)}");
                }
            }
        }

        [Fact]
        public void AllRootAndGuestBindingsInUiDefinition_ExistOnController()
        {
            var uiXml = File.ReadAllText(Path.Combine(DriverDir, "IncludeInPkg", "UiDefinitions", "ProxmoxNodeUi.xml"));

            var rootBindings = Regex.Matches(uiXml, @"""\{([A-Za-z0-9_]+)\}""")
                .Cast<Match>()
                .Select(m => m.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);
            Assert.NotEmpty(rootBindings);
            foreach (var propKey in rootBindings)
            {
                Assert.Contains(propKey, ProxmoxNodeController.DefinedRootPropertyKeys);
            }

            var guestBindings = Regex.Matches(uiXml, @"\$guest\.([A-Za-z0-9_]+)|\{\.([A-Za-z0-9_]+)\}")
                .Cast<Match>()
                .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
                .ToHashSet(StringComparer.Ordinal);
            Assert.NotEmpty(guestBindings);
            foreach (var guestProp in guestBindings)
            {
                Assert.Contains(guestProp, ProxmoxNodeController.DefinedGuestPropertyKeys);
            }
        }

        [Fact]
        public void DriverDataJson_HasRequiredCrestronExtensionFields()
        {
            var jsonPath = Path.Combine(DriverDir, "Extension_Proxmox_VE_IP.json");
            var root = JObject.Parse(File.ReadAllText(jsonPath));
            var general = root["CrestronSerialDeviceApi"]?["GeneralInformation"] as JObject;
            var ext = general?["ExtensionDeviceData"] as JObject;
            var comm = root["CrestronSerialDeviceApi"]?["Api"]?["Communication"] as JObject;

            Assert.NotNull(general);
            Assert.NotNull(ext);
            Assert.NotNull(comm);
            Assert.True(ext.Value<bool>("IsExtensionDevice"));
            Assert.Equal("Utility", general.Value<string>("DeviceType"));
            Assert.Equal("16.00.000", general.Value<string>("SdkVersion"));
            Assert.Equal("Proxmox", general.Value<string>("Manufacturer"));
            Assert.True(Guid.TryParse(general.Value<string>("Guid"), out _));
            Assert.Equal(1, comm.Value<int>("CommunicationType"));
            Assert.Equal(8006, comm.Value<int>("Port"));
        }

        [Fact]
        public void UiDefinitionXml_IsWellFormedXml()
        {
            var uiPath = Path.Combine(DriverDir, "IncludeInPkg", "UiDefinitions", "ProxmoxNodeUi.xml");
            var doc = new XmlDocument();
            doc.Load(uiPath);
            Assert.Equal("uidefinition", doc.DocumentElement?.Name);
        }
    }
}
