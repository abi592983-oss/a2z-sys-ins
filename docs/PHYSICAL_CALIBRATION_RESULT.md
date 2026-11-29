# Physical calibration result — development machine (2026-11-29)

## Machine and tools

- OS: Windows 11 Home 25H2, build 26200, x64; run elevated (`IsAdministrator=true`).
- CPU: Intel Core i7-14700K (reported by Win32_Processor).
- Storage: `SK hynix PVC10 HFS001TEM9X173N`, 1024.2 GB NVMe, firmware `HPS2`, behind an Intel RST VMD controller.
- Ground truth: CrystalDiskInfo 9.9.2 portable `/CopyExit` (pinned SHA-256, valid Authenticode signature from CrystalMark Inc.).
- Secondary tool: official smartmontools 7.5 `smartctl.exe` (valid Authenticode signature from SignPath Foundation).

Raw evidence is retained under `artifacts/calibration/` (gitignored): `DiskInfo-ground-truth.txt`, `smartctl-*.json`, `physical-report.json`, `physical-diagnostic-log.txt`, `harness-run.txt`.

## Ground truth vs. Inspector result

| Field | CrystalDiskInfo 9.9.2 | Inspector (CrystalDiskInfo fallback) | Match |
|---|---|---|---|
| SMART source | NVMe health log | `CrystalDiskInfo /CopyExit` | yes |
| Critical warning | 0 | 0 | yes |
| Available spare | 100% | 100% | yes |
| Available spare threshold | 5% | 5% | yes |
| Percentage used | 0 | 0 → 100% life remaining / 0% endurance used | yes |
| Media/data integrity errors | 0 | 0 | yes |
| Error log entries | 0 | 0 | yes |
| Temperature | 31–32 °C | 31.85 °C (NVMe composite Kelvin converted to °C) | yes |
| Overall condition | Good (100%) | `No flagged indicators in available data` | yes, without importing CDI's health percentage |

The Inspector did **not** copy CrystalDiskInfo's `100 %` health presentation. The 100% remaining value is derived from the NVMe standard `percentage_used` field, keeping condition and endurance separate.

Serial identity is **not** validated on this host: WMI exposes `FD5B_42CE_BC8F_9D54_ACE4_2E00_51FD_39F8.` while CrystalDiskInfo reports the real serial `5MEAN00581480AD27`. The drive was matched by model/capacity and the evidence is labelled `Matched by model/capacity (serial not validated)` with `SerialValidated=false`. This is the conservative, intended outcome.

## `smartctl` primary path

`smartctl --scan-open` enumerated `/dev/sda` as NVMe, but `-a -j /dev/sda` failed even elevated:

```
Read NVMe Identify Controller failed: IOCTL_STORAGE_QUERY_PROPERTY(NVMe) failed, Error=1
```

This is a host/VMD-controller limitation, not a parser defect. The Windows ATA fallback and then the CrystalDiskInfo fallback were used instead, which is the documented evidence hierarchy. `smartctl` calibration on a non-VMD NVMe machine remains open.

## CPU stress lab

First attempt (without the app's PawnIO fallback) refused before applying load because LibreHardwareMonitor exposed no CPU temperature sensor. After running the same PawnIO fallback the UI uses, 23 CPU temperature sensors became available and the staged test ran.

Result: `Safety abort` at the **87 °C early-abort threshold** after ~14 seconds (20 samples, baseline 43 °C, highest recorded sample 85 °C — the abort decision was made on a telemetry read that was not persisted as a sample). Stages reached 40% target; observed load peaked around 90% on this E/P-core host. The test stopped without needing the 90 °C hard limit.

A second calibration defect was found and fixed here: the preflight refused any machine whose average core-clock range exceeded 50%. That baseline is not used for throttling decisions (the stress-established baseline is), so legitimate idle clock gating on E/P-core CPUs blocked an otherwise safe thermal test. The condition is now recorded as a limitation and the preflight baseline clock is left unset; the sustained clock-collapse/surge rules still apply under load.

The temporary, hash-verified PawnIO 2.2.0 driver was installed for sensor access and then uninstalled by the application. Its kernel service is still loaded (`sc query PawnIO` shows `RUNNING`): a non-stoppable kernel driver can only be fully removed after a Windows restart. A manual elevated `sc delete PawnIO` was attempted but the UAC confirmation was cancelled, so no further system change was made. The driver was not present before this calibration run. Restarting Windows, or relaunching Inspector elevated so its ownership-gated startup recovery runs, will complete removal.

## Defects found by this physical run and fixed

1. CrystalDiskInfo fallback was invoked only when a drive had **zero** SMART attributes. Here the Windows ATA fallback produced 9 unvalidated attributes, so the fallback never ran. Trigger is now "no semantics-validated SMART evidence and no NVMe health".
2. The CDI text parser expected an older `Drive Name:` / CSV layout. CrystalDiskInfo 9.9.2 writes `Model :` plus space-separated hex NVMe fields. The parser now handles both formats and maps standard NVMe health-log IDs into `NvmeHealthRecord`.
3. The packaged-path guard appended a separator to an already trailing-separated `AppDomain.BaseDirectory`, so the signed executable was never found. Fixed by trimming the base path first.
4. NVMe composite temperature is in Kelvin; it was previously discarded by the 0–150 °C range check. Now converted to °C.
5. Evidence quality was labelled "Serial/model matched" even when serials differed. It now reports model/capacity matching explicitly.
6. The preflight clock-range rule refused the stress test on idle E/P-core hardware even though its baseline is not used for throttling conclusions. It is now a recorded limitation rather than a refusal.

Regression coverage for (2) was added in `tests/A2ZSysIns.Tests/CrystalDiskInfoFallbackTests.cs`.

## Verification

- `dotnet build A2ZSysIns.sln -c Release -p:Platform=x64`: 0 warnings, 0 errors.
- `dotnet test ... -p:Platform=x64`: 43/43 passing.
- Synthetic lab: 60/60 passing across 12 scenario families.

## Still open

- Obtain a **completed** (non-aborted) 60-second stress result on a well-cooled machine to calibrate the loaded-clock and "warm but acceptable" bands; this host aborts at 87 °C within seconds. The 87 °C early-abort path itself is now physically verified.
- Repeat `smartctl` NVMe acquisition on a non-VMD controller.
- Calibrate against a known-fault drive (pending/uncorrectable sectors) and a known-good SATA SSD with a validated `SSD_Life_Left` normalized value.
