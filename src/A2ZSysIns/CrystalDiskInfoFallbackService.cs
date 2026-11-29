using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace A2ZSysIns
{
    // Last-resort storage evidence provider. CrystalDiskInfo is used headlessly only
    // as an evidence source; A2Z interpretation and reporting remain authoritative.
    internal static class CrystalDiskInfoFallbackService
    {
        internal sealed class Block
        {
            public string Model;
            public string Serial;
            public string Firmware;
            public string Health;
            public long? SizeBytes;
            public readonly List<SmartAttributeRecord> Attributes = new List<SmartAttributeRecord>();
            public string Raw;
        }

        public static bool TryCollect(InspectionReport report, DriveInfoRecord drive)
        {
            var executable = FindExecutable();
            if (executable == null)
            {
                EvidenceEngine.Record(report, drive.DeviceId + " CrystalDiskInfo fallback", "CrystalDiskInfo", "Unavailable",
                    "No signed portable CrystalDiskInfo executable was found in the application's tools\\CrystalDiskInfo folder. External paths are not executed.");
                return false;
            }
            string signer;
            if (!IsSignedExecutable(executable, out signer))
            {
                EvidenceEngine.Record(report, drive.DeviceId + " CrystalDiskInfo fallback", "CrystalDiskInfo", "Unavailable",
                    "The packaged CrystalDiskInfo executable has no embedded Authenticode signature and was not executed.");
                return false;
            }
            EvidenceEngine.Log(report, "CrystalDiskInfo executable verified", Path.GetFileName(executable) + "; signer=" + signer);

            string tempRoot = null;
            try
            {
                var sourceDir = Path.GetDirectoryName(executable);
                tempRoot = Path.Combine(Path.GetTempPath(), "A2Z-CDI-" + Guid.NewGuid().ToString("N"));
                CopyDirectory(sourceDir, tempRoot);
                var tempExe = Path.Combine(tempRoot, Path.GetFileName(executable));
                var output = Path.Combine(tempRoot, "DiskInfo.txt");
                if (File.Exists(output)) File.Delete(output);

                EvidenceEngine.Log(report, "CrystalDiskInfo fallback started", Path.GetFileName(executable) + " /CopyExit");
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = tempExe, Arguments = "/CopyExit", WorkingDirectory = tempRoot,
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    process.Start();
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(35000))
                    {
                        try { process.Kill(); } catch { }
                        throw new TimeoutException("CrystalDiskInfo /CopyExit timed out after 35 seconds.");
                    }
                    System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { stdout, stderr }, 5000);
                    EvidenceEngine.Log(report, "CrystalDiskInfo fallback process", "Exit=" + process.ExitCode + "\nstdout:\n" + stdout.Result + "\nstderr:\n" + stderr.Result);
                }

                if (!File.Exists(output)) throw new InvalidOperationException("CrystalDiskInfo completed without creating DiskInfo.txt.");
                var raw = ReadText(output);
                if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("CrystalDiskInfo produced an empty DiskInfo.txt.");
                var match = MatchDrive(ParseBlocks(raw), drive);
                if (match == null) throw new InvalidOperationException("CrystalDiskInfo returned storage data, but no drive block could be matched safely to this WMI drive.");

                Apply(drive, match);
                drive.RawEvidence = "CrystalDiskInfo /CopyExit\n" + match.Raw;
                EvidenceEngine.Record(report, drive.DeviceId + " SMART", "CrystalDiskInfo", "Measured",
                    "Headless CrystalDiskInfo evidence matched to the WMI drive identity; A2Z interpretation remains independent.", match.Raw);
                return true;
            }
            catch (Exception ex)
            {
                EvidenceEngine.Record(report, drive.DeviceId + " CrystalDiskInfo fallback", "CrystalDiskInfo", "Failed", ex.GetBaseException().Message);
                return false;
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(tempRoot)) { try { Directory.Delete(tempRoot, true); } catch { } }
            }
        }

        private static string ReadText(string path)
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            return Encoding.UTF8.GetString(bytes);
        }

        // Only the executable shipped inside the application package may be launched
        // while Inspector runs elevated. Environment variables, Desktop and Program
        // Files paths are deliberately ignored: they are user-writable and would allow
        // arbitrary code to run with administrator rights.
        private static string FindExecutable()
        {
            var root = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var portableRoot = Path.GetFullPath(Path.Combine(root, "tools", "CrystalDiskInfo"));
            if (!portableRoot.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
            if (!Directory.Exists(portableRoot)) return null;
            foreach (var name in new[] { "DiskInfo64S.exe", "DiskInfo64.exe" })
            {
                var candidate = Path.GetFullPath(Path.Combine(portableRoot, name));
                if (!candidate.StartsWith(portableRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        private static bool IsSignedExecutable(string path, out string signer)
        {
            signer = "";
            try
            {
                var certificate = X509Certificate.CreateFromSignedFile(path);
                signer = certificate.Subject ?? "";
                return !string.IsNullOrWhiteSpace(signer);
            }
            catch (Exception ex)
            {
                signer = ex.GetBaseException().Message;
                return false;
            }
        }

        internal static List<Block> ParseBlocks(string text)
        {
            var result = new List<Block>();
            var lines = (text ?? string.Empty).Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            Block current = null;
            var body = new StringBuilder();
            foreach (var line in lines)
            {
                var header = Regex.Match(line, @"^\s*(?:Drive Name|Model)\s*:\s*(?<model>.+)$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                if (header.Success)
                {
                    if (current != null) FinishBlock(current, body.ToString());
                    current = new Block { Model = header.Groups["model"].Value.Trim() };
                    result.Add(current);
                    body = new StringBuilder();
                    continue;
                }
                if (current != null) body.AppendLine(line);
            }
            if (current != null) FinishBlock(current, body.ToString());
            return result;
        }

        private static void FinishBlock(Block block, string body)
        {
            block.Raw = body.ToString().Trim();
            block.Serial = Field(body, "Serial Number");
            block.Firmware = FirstField(body, "Firmware", "Firmware Version and Revision");
            block.Health = Field(body, "Health Status");
            block.SizeBytes = ParseSize(Field(body, "Disk Size"));
            foreach (var line in body.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
                AddAttribute(block, line);
        }

        private static void AddAttribute(Block block, string line)
        {
            // Legacy CSV export: "5, Reallocated Sectors Count, 0, 100"
            var csv = Regex.Match(line, @"^\s*(?<id>\d+)\s*,\s*(?<name>[^,]+?)\s*,\s*(?<value>[^,]+?)\s*,\s*(?<threshold>[^\r\n]+?)\s*$");
            if (csv.Success)
            {
                int id; long value; long threshold = 0;
                if (!int.TryParse(csv.Groups["id"].Value.Trim(), out id)) return;
                if (!TryNumber(csv.Groups["value"].Value.Trim(), out value)) return;
                TryNumber(csv.Groups["threshold"].Value.Trim(), out threshold);
                var raw = csv.Groups["value"].Value.Trim();
                block.Attributes.Add(new SmartAttributeRecord { Id = id, Name = csv.Groups["name"].Value.Trim(), NormalizedValue = value, RawValue = value, Threshold = threshold, RawString = raw, Source = "CrystalDiskInfo", SemanticsValidated = false });
                return;
            }
            // CrystalDiskInfo 9.x export: "01 000000000000 Critical Warning"
            var nvme = Regex.Match(line, @"^\s*(?<id>[0-9A-Fa-f]{2})\s+(?<raw>[0-9A-Fa-f]{1,16})\s+(?<name>[^\r\n].*?)\s*$");
            if (!nvme.Success) return;
            var idValue = Convert.ToInt32(nvme.Groups["id"].Value, 16);
            ulong rawValue;
            if (!ulong.TryParse(nvme.Groups["raw"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rawValue) || rawValue > long.MaxValue) return;
            var rawText = nvme.Groups["raw"].Value.Trim();
            block.Attributes.Add(new SmartAttributeRecord { Id = idValue, Name = nvme.Groups["name"].Value.Trim(), NormalizedValue = (long)rawValue, RawValue = (long)rawValue, Threshold = 0, RawString = rawText, Source = "CrystalDiskInfo", SemanticsValidated = false });
        }

        private static string FirstField(string body, params string[] names)
        {
            foreach (var name in names)
            {
                var value = Field(body, name);
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            return string.Empty;
        }

        private static Block MatchDrive(IEnumerable<Block> blocks, DriveInfoRecord drive)
        {
            var list = blocks.ToList();
            if (!string.IsNullOrWhiteSpace(drive.Serial))
            {
                var serialMatches = list.Where(x => string.Equals(x.Serial?.Trim(), drive.Serial.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (serialMatches.Count == 1) return serialMatches[0];
                if (serialMatches.Count > 1) return null;
            }
            var modelMatches = list.Where(x => ModelMatches(x.Model, drive.Model)).ToList();
            if (modelMatches.Count == 1) return modelMatches[0];
            if (modelMatches.Count == 0 || drive.SizeBytes <= 0) return null;
            var sizeMatches = modelMatches.Where(x => x.SizeBytes.HasValue && Math.Abs(x.SizeBytes.Value - drive.SizeBytes) <= Math.Max(1024L * 1024L, drive.SizeBytes / 100)).ToList();
            return sizeMatches.Count == 1 ? sizeMatches[0] : null;
        }

        private static void Apply(DriveInfoRecord drive, Block block)
        {
            drive.SmartDataSource = "CrystalDiskInfo /CopyExit";
            drive.SmartDeviceType = "CrystalDiskInfo provider";
            drive.Transport = "CrystalDiskInfo";
            drive.StorageEvidence.Source = "CrystalDiskInfo /CopyExit";
            drive.StorageEvidence.Availability = "Measured";
            drive.StorageEvidence.SerialValidated = !string.IsNullOrWhiteSpace(block.Serial) && !string.IsNullOrWhiteSpace(drive.Serial) &&
                string.Equals(block.Serial.Trim(), drive.Serial.Trim(), StringComparison.OrdinalIgnoreCase);
            drive.StorageEvidence.Quality = drive.StorageEvidence.SerialValidated ? "Serial/model matched" : "Matched by model/capacity (serial not validated)";
            drive.StorageEvidence.DeviceType = "CrystalDiskInfo provider";
            drive.StorageEvidence.Transport = "CrystalDiskInfo";
            drive.StorageEvidence.HasAtaSmart = block.Attributes.Count > 0;
            if (!string.IsNullOrWhiteSpace(block.Firmware)) drive.Firmware = block.Firmware;
            if (!string.IsNullOrWhiteSpace(block.Health)) drive.SmartStatus = "CrystalDiskInfo: " + block.Health;
            foreach (var attr in block.Attributes)
            {
                var existing = drive.SmartAttributes.FirstOrDefault(x => x.Id == attr.Id && string.Equals(x.Name, attr.Name, StringComparison.OrdinalIgnoreCase));
                if (existing == null) drive.SmartAttributes.Add(attr);
                else { existing.RawValue = attr.RawValue; existing.NormalizedValue = attr.NormalizedValue; existing.Threshold = attr.Threshold; existing.RawString = attr.RawString; existing.Source = "CrystalDiskInfo"; }
                if (attr.Id.HasValue && attr.RawValue.HasValue) drive.Attributes["CDI_" + attr.Id.Value] = attr.RawValue.Value;
                var name = attr.Name ?? string.Empty;
                if ((name.IndexOf("SSD Life Left", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Lifetime Remaining", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Life Left", StringComparison.OrdinalIgnoreCase) >= 0) && attr.RawValue.HasValue)
                {
                    var life = attr.RawValue.Value;
                    if (life >= 0 && life <= 100)
                    {
                        drive.RemainingLifePercent = life;
                        drive.LifeMeaning = "CrystalDiskInfo-reported device endurance/life remaining; not a failure probability.";
                        drive.EnduranceUsedPercent = 100 - life;
                        drive.EnduranceMeaning = "Derived as 100 minus the explicitly reported life-remaining value; not overall health.";
                        drive.StorageEvidence.HasEndurance = true;
                    }
                }
                if (name.IndexOf("Temperature", StringComparison.OrdinalIgnoreCase) >= 0 && attr.RawValue.HasValue && attr.RawValue.Value >= -40 && attr.RawValue.Value <= 150)
                {
                    drive.TemperatureC = attr.RawValue.Value;
                    drive.StorageEvidence.HasTemperature = true;
                }
            }
            // CrystalDiskInfo 9.x NVMe export uses standard SMART/Health log IDs.
            // Preserve them as the same NvmeHealth structure smartctl would produce,
            // so the existing interpretation layer stays authoritative.
            long FieldValue(int id) => block.Attributes.Where(x => x.Id == id && x.RawValue.HasValue).Select(x => x.RawValue.Value).FirstOrDefault();
            var isNvme = block.Attributes.Any(x => x.Id <= 0x0F);
            if (isNvme)
            {
                var used = FieldValue(0x05);
                drive.NvmeHealth = new NvmeHealthRecord
                {
                    CriticalWarning = FieldValue(0x01),
                    AvailableSparePercent = FieldValue(0x03),
                    AvailableSpareThresholdPercent = FieldValue(0x04),
                    PercentageUsed = used >= 0 && used <= 100 ? used : (double?)null,
                    MediaErrors = FieldValue(0x0E),
                    ErrorLogEntries = FieldValue(0x0F)
                };
                drive.Attributes["NVMe_critical_warning"] = FieldValue(0x01);
                drive.Attributes["NVMe_media_errors"] = FieldValue(0x0E);
                var composite = FieldValue(0x02);
                if (composite >= 200 && composite <= 500)
                {
                    // NVMe composite temperature is reported in Kelvin by the standard.
                    var celsius = composite - 273.15;
                    drive.TemperatureC = celsius;
                    drive.NvmeHealth.TemperatureC = celsius;
                    drive.StorageEvidence.HasTemperature = true;
                    drive.StorageEvidence.UnavailableFields.Remove("Temperature");
                }
                drive.SmartDeviceType = "nvme";
                drive.StorageEvidence.HasNvmeHealth = true;
            }

            drive.StorageEvidence.UnavailableFields.Remove("SMART health data");
            if (block.Attributes.Count == 0) drive.StorageEvidence.UnavailableFields.Add("SMART attributes");
        }

        private static string Field(string body, string name)
        {
            var match = Regex.Match(body ?? string.Empty, @"(?m)^\s*" + Regex.Escape(name) + @"\s*:\s*(?<value>[^\r\n]*)");
            return match.Success ? match.Groups["value"].Value.Trim() : string.Empty;
        }

        private static long? ParseSize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var match = Regex.Match(text, @"(?<value>[0-9.]+)\s*(?<unit>TB|GB|MB|KB|B)?", RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            double value;
            if (!double.TryParse(match.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return null;
            var unit = match.Groups["unit"].Value.ToUpperInvariant();
            var multiplier = unit == "TB" ? Math.Pow(1024, 4) : unit == "GB" ? Math.Pow(1024, 3) : unit == "MB" ? Math.Pow(1024, 2) : unit == "KB" ? 1024 : 1;
            return (long)(value * multiplier);
        }

        private static bool TryNumber(string text, out long value)
        {
            value = 0; double d;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d) || d > long.MaxValue || d < long.MinValue) return false;
            value = (long)d; return true;
        }

        private static string Normalize(string value) => (value ?? string.Empty).Trim().Replace("  ", " ");

        private static bool ModelMatches(string cdiModel, string wmiModel)
        {
            var a = Normalize(cdiModel); var b = Normalize(wmiModel);
            if (a.Length == 0 || b.Length == 0) return false;
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            // WMI often prefixes the interface ("NVMe <model>") while CDI reports
            // only the device model. Accept a suffix match only when unambiguous.
            return b.EndsWith(a, StringComparison.OrdinalIgnoreCase) || a.EndsWith(b, StringComparison.OrdinalIgnoreCase);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
            foreach (var directory in Directory.GetDirectories(source)) CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
