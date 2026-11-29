using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;

namespace A2ZSysIns.Tests
{
    [TestClass]
    public sealed class CrystalDiskInfoFallbackTests
    {
        [TestMethod]
        public void ParsesCrystalDiskInfo99TextExport()
        {
            // Exact shape produced by the pinned CrystalDiskInfo 9.9.2 /CopyExit
            // export that physical calibration captured on the HP/NVMe machine.
            var text = string.Join("\n",
                "----------------------------------------------------------------------------",
                " (01) SK hynix PVC10 HFS001TEM9X173N",
                "----------------------------------------------------------------------------",
                "           Model : SK hynix PVC10 HFS001TEM9X173N",
                "        Firmware : HPS2",
                "   Serial Number : 5MEAN00581480AD27",
                "       Disk Size : 1024.2 GB",
                "    Health Status : Good (100 %)",
                "-- S.M.A.R.T. --------------------------------------------------------------",
                "ID RawValues(6) Attribute Name",
                "01 000000000000 Critical Warning",
                "03 000000000064 Available Spare",
                "05 000000000000 Percentage Used",
                "0E 000000000000 Media and Data Integrity Errors");

            var blocks = CrystalDiskInfoFallbackService.ParseBlocks(text);
            Assert.AreEqual(1, blocks.Count);
            Assert.AreEqual("SK hynix PVC10 HFS001TEM9X173N", blocks[0].Model);
            Assert.AreEqual("5MEAN00581480AD27", blocks[0].Serial);
            Assert.AreEqual("HPS2", blocks[0].Firmware);
            Assert.AreEqual("Good (100 %)", blocks[0].Health);
            Assert.AreEqual(4, blocks[0].Attributes.Count);
            var used = blocks[0].Attributes.Single(x => x.Name == "Percentage Used");
            Assert.AreEqual(5, used.Id);
            Assert.AreEqual(0L, used.RawValue.Value, "NVMe percentage_used must come from the hex raw counter.");
            var spare = blocks[0].Attributes.Single(x => x.Name == "Available Spare");
            Assert.AreEqual(100L, spare.RawValue.Value);
        }

        [TestMethod]
        public void ParsesLegacyCsvExport()
        {
            var text = string.Join("\n",
                "Drive Name: Example SATA SSD",
                "Serial Number: SN-123",
                "Firmware Version and Revision: 1.0",
                "Disk Size: 512.1 GB",
                "Health Status: Good",
                "5, Reallocated Sectors Count, 3, 100");
            var blocks = CrystalDiskInfoFallbackService.ParseBlocks(text);
            Assert.AreEqual(1, blocks.Count);
            Assert.AreEqual(3L, blocks[0].Attributes.Single(x => x.Id == 5).RawValue.Value);
        }
    }
}
