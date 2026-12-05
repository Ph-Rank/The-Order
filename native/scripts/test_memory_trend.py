import unittest
from memory_trend import memory_trend


def recording(values, *, warmup=900, step=10, window=900):
    return [dict(elapsedMs=(warmup + i * window + j) * 1000,
                 privateBytes=value + (2**20 if (j // step) % 2 else -2**20))
            for i, value in enumerate(values) for j in range(0, window, step)]


class MatureMemoryTrendTests(unittest.TestCase):
    def test_slow_growth_under_old_absolute_allowance_is_rejected(self):
        trend = memory_trend(recording([500 * 2**20 + i * 2**20 for i in range(7)]))
        self.assertTrue(trend["sustainedGrowth"])
        self.assertLess(trend["endpointGain"], 256 * 2**20)

    def test_original_independent_gate_window_medians_are_rejected(self):
        values = [512.3496, 519.3184, 527.2168, 534.4941, 545.0918, 544.9844, 549.3320]
        self.assertTrue(memory_trend(recording([v * 2**20 for v in values]))["sustainedGrowth"])

    def test_fixed_plateau_with_gc_noise_is_not_called_growth(self):
        self.assertFalse(memory_trend(recording([500 * 2**20] * 7))["sustainedGrowth"])

    def test_noisy_medians_are_not_called_a_monotonic_leak(self):
        trend = memory_trend(recording([v * 2**20 for v in [500, 550, 485, 530, 495, 510, 500]]))
        self.assertFalse(trend["sustainedGrowth"])
        self.assertGreater(trend["lateWindowRange"], 0)

    def test_initial_warmup_does_not_override_mature_plateau(self):
        points = [dict(elapsedMs=t * 1000, privateBytes=t * 500000) for t in range(0, 900, 10)]
        self.assertFalse(memory_trend(points + recording([500 * 2**20] * 7))["sustainedGrowth"])

    def test_incomplete_or_sparse_windows_cannot_claim_stability(self):
        self.assertIsNone(memory_trend(recording([500 * 2**20] * 3))["sustainedGrowth"])
        self.assertIsNone(memory_trend(recording([500 * 2**20] * 7, step=300))["sustainedGrowth"])

    def test_decreasing_resource_curve_is_not_called_growth(self):
        self.assertFalse(memory_trend(recording([(550 - i * 5) * 2**20 for i in range(7)]))["sustainedGrowth"])

    def test_clock_reuse_and_non_finite_resource_values_are_rejected(self):
        with self.assertRaises(ValueError):
            memory_trend([dict(elapsedMs=1000, privateBytes=1)] * 10)
        with self.assertRaises(ValueError):
            memory_trend([dict(elapsedMs=1000, privateBytes=float("nan"))])


if __name__ == "__main__":
    unittest.main()
