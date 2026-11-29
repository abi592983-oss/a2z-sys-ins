using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace A2ZSysIns.Tests
{
    [TestClass]
    public class CpuTelemetryValidationTests
    {
        [TestMethod]
        public void CadenceTrackerLearnsRealUpdateInterval()
        {
            var tracker = new TelemetryCadenceTracker();
            var start = DateTime.UtcNow;
            Assert.IsTrue(tracker.Observe(10, start));
            Assert.IsFalse(tracker.Observe(10, start.AddMilliseconds(50)));
            Assert.IsTrue(tracker.Observe(20, start.AddMilliseconds(100)));
            Assert.IsTrue(tracker.Observe(30, start.AddMilliseconds(200)));
            Assert.AreEqual(100d, tracker.EstimatedUpdateMilliseconds.Value, 0.001);
        }

        [TestMethod]
        public void StressSamplingNeverUsesSlowerThanFiftyMillisecondsForSafety()
        {
            var sampler = new AdaptiveTelemetrySampler();
            var metrics = new CpuSafetyMetrics { TemperatureC = 50, CpuLoadPercent = 80, AverageCoreClockMHz = 2500 };
            var now = DateTime.UtcNow;
            for (var i = 0; i < 20; i++) sampler.Observe(metrics, now.AddMilliseconds(i * 50), true);
            Assert.AreEqual(50, sampler.RecommendedPollMilliseconds(true));
            Assert.IsTrue(AdaptiveTelemetrySampler.SafetyPollMilliseconds <= 50);
        }

        [TestMethod]
        public void RepeatedSensorValueIsObservedButNotClaimedAsFreshChange()
        {
            var tracker = new TelemetryCadenceTracker();
            var t = DateTime.UtcNow;
            Assert.IsTrue(tracker.Observe(55, t));
            Assert.IsFalse(tracker.Observe(55, t.AddMilliseconds(50)));
            Assert.IsFalse(tracker.Observe(55, t.AddMilliseconds(100)));
            Assert.IsTrue(tracker.Observe(56, t.AddMilliseconds(150)));
            Assert.AreEqual(150d, tracker.EstimatedUpdateMilliseconds.Value, 0.001);
        }

        [TestMethod]
        public void StressSamplesCarryCpuRamGpuAndCorrelationInputsFromSameTimestamp()
        {
            var sample = new CpuStressSample
            {
                CapturedAt = DateTime.UtcNow,
                ElapsedMilliseconds = 250,
                ObservedCpuLoadPercent = 96,
                MemoryUsedPercent = 72,
                GpuLoadPercent = 81,
                TemperatureC = 74,
                AverageCoreClockMHz = 2600,
                TelemetryPollIntervalMilliseconds = 50
            };
            Assert.AreEqual(DateTimeKind.Utc, sample.CapturedAt.Kind);
            Assert.IsTrue(sample.ElapsedMilliseconds > 0);
            Assert.IsTrue(sample.ObservedCpuLoadPercent.HasValue);
            Assert.IsTrue(sample.MemoryUsedPercent.HasValue);
            Assert.IsTrue(sample.GpuLoadPercent.HasValue);
            Assert.IsTrue(sample.AverageCoreClockMHz.HasValue);
        }

        [TestMethod]
        public void MissingGpuDoesNotCreateSyntheticGpuHistory()
        {
            var sampler = new AdaptiveTelemetrySampler();
            var metrics = new CpuSafetyMetrics { TemperatureC = 50, CpuLoadPercent = 80, AverageCoreClockMHz = 2500 };
            Assert.IsNull(metrics.GpuLoadPercent);
            sampler.Observe(metrics, DateTime.UtcNow, true);
            Assert.IsNull(metrics.GpuLoadPercent, "Optional GPU telemetry must not be fabricated.");
            Assert.AreEqual(50, sampler.RecommendedPollMilliseconds(true), "CPU safety polling must not depend on GPU telemetry.");
        }

        [TestMethod]
        public void StableTelemetryDoesNotTriggerSafetyAbortByItself()
        {
            var safety = new CpuStressSafetyMonitor();
            safety.SetStressBaseline(new[] { 2500d, 2500d, 2500d, 2500d, 2500d });
            CpuSafetyDecision decision = null;
            for (var i = 0; i < 40; i++)
            {
                decision = safety.Evaluate(new CpuSafetyMetrics { TemperatureC = 60, CpuLoadPercent = 80, AverageCoreClockMHz = 2500 }, true);
                Assert.IsFalse(decision.Abort);
            }
        }
    }
}