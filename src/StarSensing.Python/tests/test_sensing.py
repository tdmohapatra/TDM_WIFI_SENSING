"""Unit tests for STAR_SENSING Python DSP, motion, spatial, disturbance, and evaluation modules."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

import numpy as np

PY_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(PY_ROOT))

import protos.star_sensing_pb2 as pb2
from cnn_heatmap import ACTIVITY_REF_SCALE, normalize_activity_grid
from disturbance_detector import (
    DisturbanceDetector,
    LABEL_INSUFFICIENT,
    LABEL_PERSISTENT_ATTEN,
    LABEL_POSSIBLE_OBSTACLE,
    LABEL_RF_DISTURBANCE,
)
from evaluation import EvaluationSample, evaluate_predictions
from feature_extractor import enrich_signals
from map_geometry import build_router_positions
from motion_detector import MotionDetector
from signal_processor import SignalProcessor
from spatial_inference import SpatialInferencer


def _make_batch(samples: list[tuple[str, int, float, bool]]):
    batch = pb2.MeasurementBatch()
    batch.batch_id = "b1"
    for bssid, rssi, ts_sec, is_dup in samples:
        m = batch.measurements.add()
        m.bssid = bssid
        m.ssid = "TestAP"
        m.rssi_dbm = rssi
        m.is_duplicate = is_dup
        m.timestamp.seconds = int(ts_sec)
        m.timestamp.nanos = int((ts_sec - int(ts_sec)) * 1e9)
    return batch


class SignalProcessorTests(unittest.TestCase):
    def test_duplicates_ignored_and_low_rate_gates_fft(self):
        proc = SignalProcessor(window_size=12, min_samples=4, min_fft_samples=6, min_fft_rate_hz=1.0)
        # Feed 6 fresh samples at 0.5 Hz (every 2 s) + interleaved duplicates.
        out = []
        for i in range(6):
            t = 1000.0 + i * 2.0
            rssi = -55 if i % 2 == 0 else -60
            out = proc.process_batch(_make_batch([("AA:BB:CC:00:00:01", rssi, t, False)]))
            # Duplicate cached read 50 ms later must not append or alter effective Hz.
            proc.process_batch(_make_batch([("AA:BB:CC:00:00:01", rssi, t + 0.05, True)]))

        self.assertEqual(len(out), 1)
        sig = out[0]
        self.assertAlmostEqual(sig["effective_sample_rate_hz"], 0.5, places=2)
        self.assertFalse(sig["frequency_available"])
        self.assertEqual(sig["dominant_frequency"], 0.0)
        self.assertEqual(sig["spectral_energy"], 0.0)

    def test_high_rate_regular_samples_enable_fft(self):
        proc = SignalProcessor(window_size=16, min_samples=4, min_fft_samples=8, min_fft_rate_hz=1.0)
        out = []
        for i in range(12):
            t = 2000.0 + i * 0.25  # 4 Hz
            rssi = int(round(-60 + 5 * np.sin(2 * np.pi * 1.0 * (i * 0.25))))
            out = proc.process_batch(_make_batch([("AA:BB:CC:00:00:02", rssi, t, False)]))

        self.assertEqual(len(out), 1)
        sig = out[0]
        self.assertAlmostEqual(sig["effective_sample_rate_hz"], 4.0, places=1)
        self.assertTrue(sig["frequency_available"])
        self.assertGreater(sig["dominant_frequency"], 0.0)


class MotionAndCnnTests(unittest.TestCase):
    def test_false_positive_suppression_and_hysteresis(self):
        det = MotionDetector(enter_threshold=0.45, exit_threshold=0.25, min_on_batches=2, min_off_batches=2)
        # 3 calm APs, 1 noisy AP should be dampened.
        noisy_single = [
            {"bssid": "A", "raw_rssi": -60, "smoothed_rssi": -60, "variance": 4.0, "entropy": 1.0, "spectral_energy": 0.0, "cross_correlation": 0.0},
            {"bssid": "B", "raw_rssi": -62, "smoothed_rssi": -62, "variance": 0.2, "entropy": 0.1, "spectral_energy": 0.0, "cross_correlation": 0.0},
            {"bssid": "C", "raw_rssi": -65, "smoothed_rssi": -65, "variance": 0.1, "entropy": 0.1, "spectral_energy": 0.0, "cross_correlation": 0.0},
        ]
        conf_single, _ = det.detect_motion(noisy_single, now_s=10.0)
        self.assertLess(conf_single, 0.4)

        # Multi-AP sustained motion should trigger start event with hysteresis, then end cleanly.
        det.reset_baseline()
        high = [
            {"bssid": f"AP{i}", "raw_rssi": -58, "smoothed_rssi": -58, "variance": 7.5, "entropy": 1.8, "spectral_energy": 0.0, "cross_correlation": 0.6}
            for i in range(3)
        ]
        evts = []
        for k in range(3):
            _, e = det.detect_motion(high, now_s=20.0 + k * 2.0)
            evts.extend(e)
        self.assertTrue(det.motion_active)
        self.assertTrue(any("started" in x["description"].lower() for x in evts))

        calm = [
            {"bssid": f"AP{i}", "raw_rssi": -58, "smoothed_rssi": -58, "variance": 0.1, "entropy": 0.1, "spectral_energy": 0.0, "cross_correlation": 0.0}
            for i in range(3)
        ]
        end_evts = []
        for k in range(6):
            _, e = det.detect_motion(calm, now_s=30.0 + k * 2.0)
            end_evts.extend(e)
        self.assertFalse(det.motion_active)
        self.assertTrue(any("ended" in x["description"].lower() for x in end_evts))

    def test_cnn_reference_scaling_preserves_low_noise(self):
        tiny = np.full((24, 24), 0.08, dtype=np.float32)
        norm = normalize_activity_grid(tiny, ACTIVITY_REF_SCALE)
        self.assertLess(float(norm.max()), 0.05)


class SpatialAndDisturbanceTests(unittest.TestCase):
    def test_zero_degree_north_bearing_is_preserved(self):
        pos = build_router_positions({"AA:BB": -40.0}, {"AA:BB": 0.0}, map_radius_m=30.0)
        x, y = pos["AA:BB"]
        # 0 deg North => east = 0 (x == 0.5), north > 0 (y > 0.5).
        self.assertAlmostEqual(x, 0.5, places=4)
        self.assertGreater(y, 0.5)

    def test_zone_uncertainty_flagged_with_insufficient_evidence(self):
        spatial = SpatialInferencer(models_dir="nonexistent_models_dir")
        res = spatial.infer_spatial(
            [{"bssid": "AA:01", "variance": 0.5, "entropy": 0.2, "change_rate": 0.0, "cross_correlation": 0.0}],
            positions={"AA:01": (0.5, 0.6)},
            calibrated_bssids=set(),
        )
        self.assertEqual(res["location_status"], "LOCATION UNCERTAIN")
        self.assertTrue(res["zones"][0]["is_uncertain"])

    def test_disturbance_progression_uses_conservative_labels(self):
        det = DisturbanceDetector(attenuation_threshold_db=4.5, possible_obstacle_sec=5.0, persistent_sec=15.0)
        single = [{"bssid": "AA:01", "baseline_delta": -7.0, "variance": 0.5}]
        self.assertEqual(det.detect(single, now_s=1.0), [])
        self.assertEqual(single[0]["disturbance_label"], LABEL_INSUFFICIENT)

        sigs = [
            {"bssid": "AA:01", "baseline_delta": -9.0, "variance": 0.6},
            {"bssid": "AA:02", "baseline_delta": -6.0, "variance": 0.8},
        ]
        d0 = det.detect(sigs, {"AA:01": (0.7, 0.5), "AA:02": (0.6, 0.7)}, {"AA:01"}, now_s=10.0)
        self.assertEqual(d0[0]["label"], LABEL_RF_DISTURBANCE)
        d1 = det.detect(sigs, {"AA:01": (0.7, 0.5), "AA:02": (0.6, 0.7)}, {"AA:01"}, now_s=18.0)
        self.assertEqual(d1[0]["label"], LABEL_POSSIBLE_OBSTACLE)
        d2 = det.detect(sigs, {"AA:01": (0.7, 0.5), "AA:02": (0.6, 0.7)}, {"AA:01"}, now_s=30.0)
        self.assertEqual(d2[0]["label"], LABEL_PERSISTENT_ATTEN)


class EvaluationTests(unittest.TestCase):
    def test_metrics_and_confusion_matrix(self):
        samples = [
            EvaluationSample(0, "empty_room", False, 0.05),
            EvaluationSample(2000, "empty_room", True, 0.60),  # 1 false alarm event
            EvaluationSample(4000, "person_walking", False, 0.20),
            EvaluationSample(6000, "person_walking", True, 0.85),  # 2000 ms latency
            EvaluationSample(8000, "person_stationary", False, 0.15),
        ]
        report = evaluate_predictions(samples)
        self.assertEqual(report.tp, 1)
        self.assertEqual(report.fp, 1)
        self.assertEqual(report.tn, 2)
        self.assertEqual(report.fn, 1)
        self.assertAlmostEqual(report.precision, 0.5)
        self.assertAlmostEqual(report.recall, 0.5)
        self.assertAlmostEqual(report.f1, 0.5)
        self.assertEqual(report.mean_detection_latency_ms, 2000.0)
        self.assertIn("person_walking", report.confusion_matrix)


class CorrelationTests(unittest.TestCase):
    def test_enrich_signals_drops_internal_arrays(self):
        sigs = [
            {"bssid": "A", "variance": 1.0, "_history": np.array([-60, -61, -59, -62]), "_timestamps": np.array([1, 3, 5, 7])},
            {"bssid": "B", "variance": 1.0, "_history": np.array([-70, -71, -69, -72]), "_timestamps": np.array([1, 3, 5, 7])},
        ]
        enriched, corr = enrich_signals(sigs)
        self.assertAlmostEqual(corr, 1.0, places=3)
        self.assertNotIn("_history", enriched[0])
        self.assertNotIn("_timestamps", enriched[0])


class ConfigTests(unittest.TestCase):
    def test_bearing_store_resolves_and_normalizes_sql_env(self):
        import os
        from bearing_store import resolve_connection_string

        prev_cs = os.environ.pop("STAR_SENSING_CS", None)
        prev_sql = os.environ.get("SQL_CONNECTION_STRING")
        try:
            os.environ["SQL_CONNECTION_STRING"] = (
                r"Server=localhost\SQLEXPRESS;Database=StarSensing;"
                "Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False;"
            )
            cs = resolve_connection_string()
            self.assertIn(r"localhost\SQLEXPRESS", cs)
            self.assertIn("Trusted_Connection=yes", cs)
            self.assertIn("TrustServerCertificate=yes", cs)
            self.assertIn("Encrypt=no", cs)
        finally:
            if prev_cs is not None:
                os.environ["STAR_SENSING_CS"] = prev_cs
            if prev_sql is not None:
                os.environ["SQL_CONNECTION_STRING"] = prev_sql
            else:
                os.environ.pop("SQL_CONNECTION_STRING", None)


class NumericalStabilityTests(unittest.TestCase):
    def test_zero_variance_nan_and_empty_inputs(self):
        from feature_extractor import shannon_entropy, stability_index, compute_cross_correlations

        self.assertEqual(shannon_entropy(np.array([-60.0, -60.0, -60.0])), 0.0)
        self.assertEqual(shannon_entropy(np.array([np.nan, np.inf, -np.inf, -60.0])), 0.0)
        self.assertEqual(stability_index([]), 1.0)
        per, avg = compute_cross_correlations([])
        self.assertEqual(per, {})
        self.assertEqual(avg, 0.0)

    def test_duplicate_timestamps_and_extreme_rssi(self):
        proc = SignalProcessor(window_size=12, min_samples=3)
        batch = _make_batch([
            ("AA:BB:CC:00:00:99", -120, 500.0, False),
            ("AA:BB:CC:00:00:99", -10, 500.0, False),
            ("AA:BB:CC:00:00:99", -60, 500.0, False),
        ])
        out = proc.process_batch(batch)
        # Same timestamp + changing values still never divides by zero or yields NaN/Inf.
        for sig in out:
            self.assertTrue(np.isfinite(sig["variance"]))
            self.assertTrue(np.isfinite(sig["change_rate"]))
            self.assertTrue(np.isfinite(sig["effective_sample_rate_hz"]))

    def test_correlation_bounds_and_constant_series(self):
        from feature_extractor import compute_cross_correlations
        sigs = [
            {"bssid": "A", "_history": np.array([-60.0, -60.0, -60.0, -60.0]), "_timestamps": np.array([1, 3, 5, 7])},
            {"bssid": "B", "_history": np.array([-60.0, -65.0, -55.0, -60.0]), "_timestamps": np.array([1, 3, 5, 7])},
            {"bssid": "C", "_history": np.array([-70.0, -75.0, -65.0, -70.0]), "_timestamps": np.array([1, 3, 5, 7])},
        ]
        per, avg = compute_cross_correlations(sigs)
        self.assertEqual(per["A"], 0.0)
        self.assertAlmostEqual(per["B"], 1.0, places=4)
        self.assertAlmostEqual(avg, 1.0, places=4)


class RealTrainingTests(unittest.TestCase):
    def test_label_mapping_covers_all_valid_labels(self):
        from evaluation import VALID_LABELS, MOTION_POSITIVE_LABELS
        from train_models import LABEL_TO_TARGET

        self.assertEqual(set(LABEL_TO_TARGET.keys()), set(VALID_LABELS))
        for lbl, tgt in LABEL_TO_TARGET.items():
            self.assertEqual(tgt, 1.0 if lbl in MOTION_POSITIVE_LABELS else 0.0)

    def test_stratified_session_split_has_zero_leakage(self):
        from train_models import split_sessions_stratified

        sessions = [
            {"session_id": f"pos_{i}", "target": 1.0} for i in range(4)
        ] + [
            {"session_id": f"neg_{i}", "target": 0.0} for i in range(4)
        ]
        train_ids, test_ids = split_sessions_stratified(sessions, test_ratio=0.25, seed=42)
        self.assertEqual(set(train_ids) & set(test_ids), set())
        self.assertEqual(set(train_ids) | set(test_ids), {s["session_id"] for s in sessions})
        self.assertGreaterEqual(len(test_ids), 2)
        self.assertTrue(any(s.startswith("pos_") for s in test_ids))
        self.assertTrue(any(s.startswith("neg_") for s in test_ids))

    def test_real_dataset_never_slides_windows_across_sessions(self):
        from train_models import build_real_datasets, compute_class_weights

        def sig(var):
            return {"bssid": "AA:01", "raw_rssi": -60, "variance": var, "entropy": 0.2,
                    "cross_correlation": 0.0, "spectral_energy": 0.0, "change_rate": 0.0}

        records = [
            ("s1", "empty_room", 0.0, "b1", 1000, [sig(0.1)]),
            ("s1", "empty_room", 0.0, "b2", 3000, [sig(0.2)]),
            ("s2", "person_walking", 1.0, "b3", 5000, [sig(8.0)]),
        ]
        lx, ly, cx, cy, meta = build_real_datasets(records, {"s1", "s2"}, {}, 30.0)
        self.assertEqual(len(lx), 3)
        self.assertEqual(len(cx), 3)
        # First sample of s2 must be zero-padded before it — never containing s1's variance (0.1/0.2)!
        s2_idx = next(i for i, m in enumerate(meta) if m["session_id"] == "s2")
        self.assertEqual(float(np.sum(np.abs(lx[s2_idx][:-1]))), 0.0)
        self.assertAlmostEqual(float(lx[s2_idx][-1][0]), 8.0, places=4)
        self.assertAlmostEqual(float(ly[s2_idx]), 1.0)
        cw = compute_class_weights(ly)
        self.assertIsNotNone(cw)
        self.assertGreater(cw[1], cw[0])

    def test_real_mode_refuses_empty_labeled_sessions(self):
        import argparse, tempfile
        from unittest.mock import patch
        from train_models import _run_real_training

        args = argparse.Namespace(max_rows=0, test_split=0.25, map_radius_m=30.0, epochs=1, force=False, train_zone_self=False)
        with tempfile.TemporaryDirectory() as td, patch("train_models._load_labeled_sessions", return_value=[]):
            rc = _run_real_training(args, "Server=invalid;", Path(td), {})
            self.assertEqual(rc, 2)
            self.assertEqual(list(Path(td).glob("*.keras")), [])


if __name__ == "__main__":
    unittest.main()
