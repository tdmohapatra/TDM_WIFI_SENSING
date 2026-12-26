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


class V4RegressionTests(unittest.TestCase):
    def test_duplicate_bssid_flood_never_evicts_fresh_ap(self):
        proc = SignalProcessor(window_size=8, min_samples=2, max_tracked_bssids=32)
        # Flood 100 duplicate-only BSSIDs (previously created orphan deques and broke eviction).
        for i in range(100):
            proc.process_batch(_make_batch([(f"DD:00:00:00:00:{i:02X}", -70, 1000.0 + i * 0.1, True)]))
        self.assertEqual(len(proc.history), 0)
        # Fresh AP must still accumulate normally.
        proc.process_batch(_make_batch([("AA:BB:CC:00:00:77", -55, 2000.0, False)]))
        out = proc.process_batch(_make_batch([("AA:BB:CC:00:00:77", -58, 2002.0, False)]))
        self.assertEqual(len(out), 1)
        self.assertEqual(out[0]["bssid"], "AA:BB:CC:00:00:77")

    def test_sqlclient7_keywords_normalized_for_pyodbc(self):
        import os
        from bearing_store import resolve_connection_string

        prev = os.environ.pop("STAR_SENSING_CS", None)
        try:
            raw = "Data Source=localhost\\SQLEXPRESS;Initial Catalog=StarSensing;Integrated Security=False;User ID=sa_test;Password=pw123;Connect Timeout=4;Trust Server Certificate=True;Encrypt=False"
            cs = resolve_connection_string(raw)
            self.assertIn("Server=localhost\\SQLEXPRESS;", cs)
            self.assertIn("Database=StarSensing;", cs)
            self.assertIn("Trusted_Connection=no;", cs)
            self.assertIn("UID=sa_test;", cs)
            self.assertIn("PWD=pw123;", cs)
            self.assertIn("TrustServerCertificate=yes;", cs)
            self.assertNotIn("Connect Timeout", cs)
        finally:
            if prev is not None:
                os.environ["STAR_SENSING_CS"] = prev

    def test_persistent_attenuation_not_absorbed_by_baseline(self):
        det = MotionDetector()
        # Prime quiet baseline at -55 dBm.
        for k in range(5):
            det.detect_motion([{"bssid": "A1", "raw_rssi": -55, "smoothed_rssi": -55.0, "variance": 0.2, "entropy": 0.1, "spectral_energy": 0.0, "cross_correlation": 0.0, "is_fresh": True}], now_s=10.0 + k * 2.0)
        # Steady -7 dB drop must stay flagged (baseline frozen when |delta| >= 4.5 dB).
        for k in range(10):
            s = {"bssid": "A1", "raw_rssi": -62, "smoothed_rssi": -62.0, "variance": 0.2, "entropy": 0.1, "spectral_energy": 0.0, "cross_correlation": 0.0, "is_fresh": True}
            det.detect_motion([s], now_s=20.0 + k * 2.0)
        self.assertLessEqual(s["baseline_delta"], -6.5)

    def test_evaluation_rejects_bad_label_and_excludes_inter_session_gaps(self):
        with self.assertRaises(ValueError):
            evaluate_predictions([EvaluationSample(0, "typo_label", False, 0.1)])

        # Two 1-min sessions separated by 24h -> duration ~0.033h (NOT 24h).
        day_ms = 24 * 3_600_000
        samples = [
            EvaluationSample(0, "empty_room", False, 0.05),
            EvaluationSample(60_000, "empty_room", True, 0.8),
            EvaluationSample(day_ms, "empty_room", False, 0.05),
            EvaluationSample(day_ms + 60_000, "empty_room", False, 0.05),
        ]
        rep = evaluate_predictions(samples)
        self.assertLess(rep.duration_hours, 0.1)
        self.assertGreater(rep.false_alarms_per_hour, 20.0)

    def test_map_geometry_handles_extreme_rssi_and_none(self):
        from map_geometry import rssi_to_distance_m, positions_from_signals

        d = rssi_to_distance_m(-9999.0)
        self.assertTrue(np.isfinite(d) and d > 0)
        pos = positions_from_signals([{"bssid": "AA:01", "raw_rssi": None}], {})
        self.assertIn("AA:01", pos)

    def test_anomaly_detector_evicts_and_ignores_duplicates(self):
        from anomaly_detector import AnomalyDetector

        ad = AnomalyDetector(max_tracked_bssids=20)
        for i in range(40):
            ad.detect_anomalies([{"bssid": f"AA:00:00:00:00:{i:02X}", "raw_rssi": -60, "is_fresh": True}])
        self.assertLessEqual(len(ad.stats), 20)
        k = list(ad.stats.keys())[-1]
        prev = dict(ad.stats[k])
        ad.detect_anomalies([{"bssid": k, "raw_rssi": -10, "is_fresh": False}])
        self.assertEqual(ad.stats[k]["mean"], prev["mean"])

    def test_multi_ap_spatial_inference_returns_multiple_real_zones(self):
        spatial = SpatialInferencer(models_dir="models", use_ml_zone_model=False)
        self.assertEqual(spatial.health_status(), "spatial-cluster")
        sigs = [
            {"bssid": "AA:01", "variance": 0.8, "entropy": 0.3},
            {"bssid": "AA:02", "variance": 0.9, "entropy": 0.4},
            {"bssid": "BB:01", "variance": 3.5, "entropy": 1.2},
            {"bssid": "BB:02", "variance": 3.2, "entropy": 1.1},
            {"bssid": "CC:01", "variance": 1.1, "entropy": 0.5},
            {"bssid": "CC:02", "variance": 1.3, "entropy": 0.6},
            {"bssid": "DD:01", "variance": 2.1, "entropy": 0.9},
            {"bssid": "DD:02", "variance": 2.0, "entropy": 0.8},
        ]
        pos = {
            "AA:01": (0.20, 0.80), "AA:02": (0.23, 0.78),
            "BB:01": (0.80, 0.80), "BB:02": (0.77, 0.79),
            "CC:01": (0.80, 0.20), "CC:02": (0.78, 0.23),
            "DD:01": (0.20, 0.20), "DD:02": (0.22, 0.22),
        }
        res = spatial.infer_spatial(sigs, pos, set(pos.keys()))
        names = {z["name"] for z in res["zones"]}
        self.assertEqual(names, {"Zone A", "Zone B", "Zone C", "Zone D"})
        self.assertTrue(all(z["supporting_ap_count"] == 2 for z in res["zones"]))

    def test_dynamic_az_zones_hysteresis_and_hungarian_identity(self):
        from zone_cluster import ZoneClusterer

        zc = ZoneClusterer(max_zones=26, min_aps_per_zone=2, hysteresis_batches=3)
        # 12 APs in 6 distinct regions -> 6 zones (Zone A..F).
        centers = [(0.15, 0.85), (0.50, 0.85), (0.85, 0.85), (0.85, 0.15), (0.50, 0.15), (0.15, 0.15)]
        sigs, pos = [], {}
        for idx, (cx, cy) in enumerate(centers):
            for j in range(2):
                b = f"AA:{idx:02X}:00:00:00:{j:02X}"
                sigs.append({"bssid": b, "variance": 1.0, "entropy": 0.4})
                pos[b] = (cx + j * 0.02, cy + j * 0.01)

        z1 = zc.infer_zones(sigs, pos, set(pos.keys()))
        self.assertEqual(len(z1), 6)
        self.assertEqual({z["name"] for z in z1}, {"Zone A", "Zone B", "Zone C", "Zone D", "Zone E", "Zone F"})
        id_map_before = {tuple(z["member_bssids"]): z["zone_id"] for z in z1}

        # Drop 1 AP for 1 batch (11 APs -> target_k=5): hysteresis holds k=6!
        z2 = zc.infer_zones(sigs[:-1], pos, set(pos.keys()))
        self.assertEqual(len(z2), 6)

        # Hold 11 APs for 2 more batches -> hysteresis transitions cleanly to k=5.
        zc.infer_zones(sigs[:-1], pos, set(pos.keys()))
        z3 = zc.infer_zones(sigs[:-1], pos, set(pos.keys()))
        self.assertEqual(len(z3), 5)

        # Restore all 12 APs for 3 batches; unchanged 5 clusters retain persistent zone_ids!
        for _ in range(3):
            z4 = zc.infer_zones(sigs, pos, set(pos.keys()))
        self.assertEqual(len(z4), 6)
        matches = sum(1 for z in z4 if id_map_before.get(tuple(z["member_bssids"])) == z["zone_id"])
        self.assertGreaterEqual(matches, 5)

    def test_motion_ml_models_disabled_by_default_prevents_inflation(self):
        from unittest.mock import patch
        from server import SignalProcessorService

        cfg = {
            "sample_rate_hz": 0.5,
            "models_dir": "nonexistent_dir",
            "motion": {"use_ml_models": False},
            "spatial": {"use_ml_zone_model": False},
        }
        svc = SignalProcessorService(cfg)
        self.assertFalse(svc.use_ml_motion_models)
        self.assertIn("ml=experimental-only", svc._model_health())

        batch = _make_batch([
            ("AA:01", -60, 1000.0, False),
            ("AA:02", -62, 1000.0, False),
        ])
        with patch.object(svc.lstm, "predict", return_value=0.95), \
             patch.object(svc.cnn, "analyze", return_value=(0.90, np.zeros((24, 24), dtype=np.float32))):
            res = svc._process_batch_locked(batch)
        # Operational motion stays uninflated while experimental LSTM/CNN stay visible.
        self.assertLess(res.motion_confidence, 0.25)
        self.assertAlmostEqual(res.lstm_motion_confidence, 0.95, places=4)
        self.assertAlmostEqual(res.cnn_activity_score, 0.90, places=4)

        svc.use_ml_motion_models = True
        self.assertIn("ml=ensemble-active", svc._model_health())
        with patch.object(svc.lstm, "predict", return_value=0.95), \
             patch.object(svc.cnn, "analyze", return_value=(0.90, np.zeros((24, 24), dtype=np.float32))):
            res2 = svc._process_batch_locked(batch)
        self.assertGreaterEqual(res2.motion_confidence, 0.80)

    def test_csi_contracts_disabled_by_default_and_prevent_cross_modality(self):
        from rf_contracts import (
            CsiFrame,
            CsiSubcarrierSample,
            RfObservationEnvelope,
            RfObservationType,
            ensure_csi_only,
            ensure_rssi_only,
        )
        from csi_feature_extractor import CsiFeatureExtractor

        rssi_obs = RfObservationEnvelope(
            observation_type=RfObservationType.WINDOWS_RSSI,
            sensor_id="win-wlan0",
            device_timestamp_ms=1000,
            host_received_ms=1000,
            sequence_number=1,
            is_fresh=True,
        )
        csi_obs = RfObservationEnvelope(
            observation_type=RfObservationType.ESP32_S3_CSI,
            sensor_id="esp32-s3-01",
            device_timestamp_ms=1000,
            host_received_ms=1001,
            sequence_number=1,
            is_fresh=True,
            csi_frame=CsiFrame(
                device_id="esp32-s3-01",
                device_timestamp_us=1_000_000,
                host_received_ms=1001,
                sequence_number=1,
                subcarriers=(CsiSubcarrierSample(0, 3.0, 4.0),),
            ),
        )
        self.assertAlmostEqual(csi_obs.csi_frame.subcarriers[0].amplitude, 5.0, places=4)
        ensure_rssi_only(rssi_obs)
        ensure_csi_only(csi_obs)
        with self.assertRaises(ValueError):
            ensure_rssi_only(csi_obs)
        with self.assertRaises(ValueError):
            ensure_csi_only(rssi_obs)

        ext = CsiFeatureExtractor(enabled=False)
        self.assertEqual(ext.health_status()["status"], "DISABLED")
        out = ext.extract_features(csi_obs)
        self.assertEqual(out["status"], "UNAVAILABLE")
        self.assertIsNone(out["features"])

    def test_config_validator_enforces_safe_defaults_and_bounds(self):
        from pathlib import Path
        import yaml
        from config_validator import validate_config

        # Real repository config.yaml must validate cleanly with zero warnings.
        cfg_path = Path(__file__).resolve().parent.parent / "config.yaml"
        with open(cfg_path, "r", encoding="utf-8") as f:
            real_raw = yaml.safe_load(f)
        norm, warns = validate_config(real_raw)
        self.assertEqual(warns, [])
        self.assertFalse(norm["motion"]["use_ml_models"])
        self.assertFalse(norm["spatial"]["use_ml_zone_model"])
        self.assertFalse(norm["csi"]["enabled"])
        self.assertEqual(norm["spatial"]["max_zones"], 26)
        self.assertEqual(norm["spatial"]["min_aps_per_zone"], 2)
        self.assertEqual(norm["spatial"]["zone_count_hysteresis_batches"], 3)
        self.assertEqual(norm["activity_sequence"]["min_activity_increase_pct"], 10.0)
        self.assertEqual(norm["activity_sequence"]["min_independent_aps"], 2)
        self.assertEqual(norm["activity_sequence"]["min_window_sec"], 5.0)
        self.assertEqual(norm["activity_sequence"]["max_window_sec"], 30.0)
        self.assertEqual(norm["activity_sequence"]["max_visible_transitions"], 5)
        self.assertEqual(norm["activity_sequence"]["trail_expiration_sec"], 60.0)
        self.assertEqual(norm["attenuation_suggestions"]["min_attenuation_db"], 4.5)
        self.assertEqual(norm["attenuation_suggestions"]["min_duration_sec"], 20.0)

        # Malformed values must never silently enable experimental ML or CSI.
        bad, bad_warns = validate_config({
            "motion": {"use_ml_models": "yes"},
            "csi": {"enabled": 1},
            "spatial": {"max_zones": 99, "min_aps_per_zone": 0},
            "activity_sequence": {"min_window_sec": 40, "max_window_sec": 10},
        })
        self.assertFalse(bad["motion"]["use_ml_models"])
        self.assertFalse(bad["csi"]["enabled"])
        self.assertEqual(bad["spatial"]["max_zones"], 26)
        self.assertEqual(bad["spatial"]["min_aps_per_zone"], 1)
        self.assertGreater(bad["activity_sequence"]["max_window_sec"], bad["activity_sequence"]["min_window_sec"])
        self.assertGreaterEqual(len(bad_warns), 5)

    def test_zone_stability_all_scenarios(self):
        from zone_cluster import ZoneClusterer

        zc = ZoneClusterer(max_zones=26, min_aps_per_zone=2, hysteresis_batches=3, missing_grace_batches=6)
        centers = [(0.15, 0.85), (0.85, 0.85), (0.85, 0.15), (0.15, 0.15)]
        sigs, pos = [], {}
        for idx, (cx, cy) in enumerate(centers):
            for j in range(2):
                b = f"BB:{idx:02X}:00:00:00:{j:02X}"
                sigs.append({"bssid": b, "variance": 1.2, "entropy": 0.5})
                pos[b] = (cx + j * 0.02, cy + j * 0.01)

        # A: Stable AP population => 4 unique zone IDs.
        z0 = zc.infer_zones(sigs, pos, set(pos.keys()))
        self.assertEqual(len(z0), 4)
        self.assertEqual(len({z["zone_id"] for z in z0}), 4)
        base_ids = {tuple(z["member_bssids"]): z["zone_id"] for z in z0}

        # E/F: Fluctuating signal variance & slight centroid jitter preserve IDs.
        jitter_pos = {b: (min(0.95, p[0] + 0.015), max(0.05, p[1] - 0.01)) for b, p in pos.items()}
        fluct_sigs = [dict(s, variance=s["variance"] + (0.8 if i % 2 else -0.4)) for i, s in enumerate(sigs)]
        z_ef = zc.infer_zones(fluct_sigs, jitter_pos, set(pos.keys()))
        for z in z_ef:
            self.assertEqual(z["zone_id"], base_ids[tuple(z["member_bssids"])])

        # J: Empty batch returns [] without wiping in-memory persistent slots.
        self.assertEqual(zc.infer_zones([], pos, set()), [])
        self.assertEqual(len(zc._slots), 4)

        # B/C/D: Drop 2 APs (entire cluster 0) for 2 batches -> hysteresis holds k=4, then drops to k=3 on 3rd.
        subset = [s for s in sigs if not s["bssid"].startswith("BB:00")]
        z_miss1 = zc.infer_zones(subset, pos, set(pos.keys()))
        self.assertEqual(len(z_miss1), 4)
        zc.infer_zones(subset, pos, set(pos.keys()))
        z_miss3 = zc.infer_zones(subset, pos, set(pos.keys()))
        self.assertEqual(len(z_miss3), 3)
        # Missing cluster's slot stays parked inside 6-batch grace window, so returning restores its original zone_id!
        for _ in range(3):
            z_ret = zc.infer_zones(sigs, pos, set(pos.keys()))
        self.assertEqual(len(z_ret), 4)
        self.assertEqual(
            {tuple(z["member_bssids"]): z["zone_id"] for z in z_ret},
            base_ids,
        )

        # I: 60 APs cap cleanly at max_zones=26 with zero duplicate active IDs.
        zc_cap = ZoneClusterer(max_zones=26, min_aps_per_zone=2, hysteresis_batches=1)
        many_sigs, many_pos = [], {}
        for i in range(60):
            b = f"CC:00:00:00:00:{i:02X}"
            ang = (i / 60.0) * 2.0 * np.pi
            many_sigs.append({"bssid": b, "variance": 0.6, "entropy": 0.3})
            many_pos[b] = (float(0.5 + 0.4 * np.cos(ang)), float(0.5 + 0.4 * np.sin(ang)))
        z_cap = zc_cap.infer_zones(many_sigs, many_pos, set())
        self.assertEqual(len(z_cap), 26)
        self.assertEqual(len({z["zone_id"] for z in z_cap}), 26)

        # L: Reset clears all slots and hysteresis state cleanly.
        zc.reset()
        self.assertEqual(zc.active_k, 0)
        self.assertEqual(len(zc._slots), 0)

        # N: Fresh instance starts empty (proves persistence is in-memory only, deterministic by angle).
        zc_fresh = ZoneClusterer(max_zones=26, min_aps_per_zone=2, hysteresis_batches=3)
        self.assertEqual(len(zc_fresh._slots), 0)


if __name__ == "__main__":
    unittest.main()
