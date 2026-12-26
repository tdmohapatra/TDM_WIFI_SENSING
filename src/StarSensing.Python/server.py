import grpc
from concurrent import futures
from pathlib import Path
import threading
import time
import uuid
import logging
import yaml

import protos.star_sensing_pb2 as pb2
import protos.star_sensing_pb2_grpc as pb2_grpc

from signal_processor import SignalProcessor
from motion_detector import MotionDetector
from anomaly_detector import AnomalyDetector
from spatial_inference import SpatialInferencer
from disturbance_detector import DisturbanceDetector
from feature_extractor import enrich_signals, stability_index
from lstm_predictor import LstmMotionPredictor
from cnn_heatmap import CnnHeatmapAnalyzer
from bearing_store import BearingStore
from map_geometry import positions_from_signals
from config_validator import validate_config

logging.basicConfig(level=logging.INFO, format='%(asctime)s [%(levelname)s] %(name)s: %(message)s')
logger = logging.getLogger("StarSensing.Python")


def _classify(motion_conf: float) -> int:
    if motion_conf >= 0.8:
        return pb2.HIGH_ACTIVITY
    if motion_conf >= 0.5:
        return pb2.MODERATE_ACTIVITY
    if motion_conf >= 0.2:
        return pb2.LOW_ACTIVITY
    if motion_conf > 0.05:
        return pb2.TRANSITION
    return pb2.STATIC


class SignalProcessorService(pb2_grpc.SignalProcessorServiceServicer):
    def __init__(self, config):
        normalized, warnings = validate_config(config)
        self.config = normalized
        self.config_warnings = warnings
        config = normalized
        proc_cfg = config.get('processing', {}) or {}
        motion_cfg = config.get('motion', {}) or {}
        dist_cfg = config.get('disturbance', {}) or {}

        sample_rate = float(config.get('sample_rate_hz', 0.5))
        base_dir = Path(__file__).resolve().parent
        raw_models = Path(config.get('models_dir', 'models'))
        models_dir = raw_models if raw_models.is_absolute() else (base_dir / raw_models)
        sql_cs = config.get('sql_connection_string')
        map_radius = float(config.get('map_radius_m', 30.0))
        bearing_refresh = float(config.get('bearing_refresh_sec', 60.0))
        self.model_version = str(config.get('model_version', 'v2.0-ensemble'))
        # Serializes stateful DSP, baseline, hysteresis, LSTM buffer, and disturbance mutations.
        self._lock = threading.RLock()

        self.processor = SignalProcessor(
            window_size=int(proc_cfg.get('window_size', config.get('window_size', 12))),
            cutoff_frequency=float(proc_cfg.get('cutoff_frequency', 0.2)),
            sample_rate=sample_rate,
            min_samples=int(proc_cfg.get('min_samples', 4)),
            min_fft_samples=int(proc_cfg.get('min_fft_samples', 6)),
            min_fft_rate_hz=float(proc_cfg.get('min_fft_rate_hz', 1.0)),
            max_dt_cv=float(proc_cfg.get('max_dt_cv', 0.35)),
            motion_band_low_hz=float(proc_cfg.get('motion_band_low_hz', 0.5)),
            motion_band_high_hz=float(proc_cfg.get('motion_band_high_hz', 3.0)),
        )
        self.use_ml_motion_models = bool(motion_cfg.get('use_ml_models', False))
        self.motion_detector = MotionDetector(
            enter_threshold=float(motion_cfg.get('enter_threshold', 0.45)),
            exit_threshold=float(motion_cfg.get('exit_threshold', 0.25)),
            min_on_batches=int(motion_cfg.get('min_on_batches', 2)),
            min_off_batches=int(motion_cfg.get('min_off_batches', 3)),
            subtle_variance=float(motion_cfg.get('subtle_variance', 1.5)),
            movement_variance=float(motion_cfg.get('movement_variance', 3.0)),
            high_variance=float(motion_cfg.get('high_variance', 6.0)),
        )
        self.anomaly_detector = AnomalyDetector()
        self.disturbance_detector = DisturbanceDetector(
            attenuation_threshold_db=float(dist_cfg.get('attenuation_threshold_db', 4.5)),
            strong_attenuation_db=float(dist_cfg.get('strong_attenuation_db', 8.0)),
            possible_obstacle_sec=float(dist_cfg.get('possible_obstacle_sec', 8.0)),
            persistent_sec=float(dist_cfg.get('persistent_sec', 20.0)),
        )
        spatial_cfg = config.get('spatial', {}) or {}
        self.spatial = SpatialInferencer(
            models_dir,
            use_ml_zone_model=bool(spatial_cfg.get('use_ml_zone_model', False)),
            max_zones=int(spatial_cfg.get('max_zones', 26)),
            min_aps_per_zone=int(spatial_cfg.get('min_aps_per_zone', 2)),
            hysteresis_batches=int(spatial_cfg.get('zone_count_hysteresis_batches', 3)),
        )
        self.lstm = LstmMotionPredictor(models_dir)
        self.cnn = CnnHeatmapAnalyzer(models_dir)
        self._bearing_store = BearingStore(
            connection_string=sql_cs,
            refresh_interval_sec=bearing_refresh,
            map_radius_m=map_radius,
        )

    def _model_health(self) -> str:
        ml_mode = "ensemble-active" if self.use_ml_motion_models else "experimental-only"
        return (
            f"lstm={self.lstm.health_status()};"
            f"cnn={self.cnn.health_status()};"
            f"zone={self.spatial.health_status()};"
            f"ml={ml_mode}"
        )

    def _map_positions(
        self, request, processed: list[dict]
    ) -> tuple[dict[str, tuple[float, float]], set[str]]:
        rssi_map = {m.bssid: m.rssi_dbm for m in request.measurements}
        for p in processed:
            if p["bssid"] not in rssi_map:
                rssi_map[p["bssid"]] = p.get("raw_rssi", -70)
        bearings = self._bearing_store.bearings
        calibrated = set(bearings.keys())
        positions = positions_from_signals(
            [{"bssid": b, "raw_rssi": r} for b, r in rssi_map.items()],
            bearings,
            self._bearing_store.map_radius_m,
        )
        return positions, calibrated

    def ProcessBatch(self, request, context):
        try:
            with self._lock:
                return self._process_batch_locked(request)
        except Exception as e:
            logger.error("Error processing batch: %s", e, exc_info=True)
            context.set_code(grpc.StatusCode.INTERNAL)
            context.set_details(str(e))
            raise

    def _process_batch_locked(self, request):
            fresh_count = sum(1 for m in request.measurements if not getattr(m, "is_duplicate", False))
            dup_count = sum(1 for m in request.measurements if getattr(m, "is_duplicate", False))

            processed = self.processor.process_batch(request)
            processed, batch_corr = enrich_signals(processed)
            processed = self.anomaly_detector.detect_anomalies(processed)

            router_positions, calibrated_bssids = self._map_positions(request, processed)

            rule_conf, events = self.motion_detector.detect_motion(processed)
            lstm_conf = self.lstm.predict(processed)
            cnn_conf, cnn_grid = self.cnn.analyze(processed, router_positions)
            # Operational RF disturbance uses the rule-based detector by default so unvalidated
            # legacy ML models cannot inflate it. Experimental LSTM/CNN scores are still returned
            # separately. When motion.use_ml_models is enabled (after real holdout validation),
            # preserve the ensemble formula: max(rule, LSTM * 0.85, CNN * 0.75).
            raw_operational = (
                max(rule_conf, lstm_conf * 0.85, cnn_conf * 0.75)
                if self.use_ml_motion_models
                else rule_conf
            )
            motion_conf = self.motion_detector.smooth_ensemble_confidence(raw_operational)

            disturbances = self.disturbance_detector.detect(
                processed, router_positions, calibrated_bssids
            )
            spatial_state = self.spatial.infer_spatial(
                processed, router_positions, calibrated_bssids, precomputed_grid=cnn_grid
            )
            stab = stability_index(processed)
            freq_any = any(bool(p.get("frequency_available", False)) for p in processed)

            result = pb2.ProcessingResult()
            result.timestamp.GetCurrentTime()
            result.motion_confidence = motion_conf
            result.occupancy_confidence = spatial_state['occupancy_confidence']
            result.classification = _classify(motion_conf)
            result.active_ap_count = len(processed)
            result.stability_index = stab
            result.batch_correlation = batch_corr
            result.lstm_motion_confidence = lstm_conf
            result.cnn_activity_score = cnn_conf
            result.effective_sample_rate_hz = float(self.processor.last_batch_rate_hz)
            result.fresh_ap_count = int(fresh_count)
            result.duplicate_ap_count = int(dup_count)
            result.frequency_analysis_available = bool(freq_any)
            result.model_health = self._model_health()
            result.model_version = self.model_version
            result.motion_active = bool(self.motion_detector.motion_active)
            result.location_status = str(spatial_state.get('location_status', 'LOCATION UNCERTAIN'))

            for p in processed:
                sig_msg = result.signals.add()
                sig_msg.bssid = p['bssid']
                sig_msg.ssid = p['ssid']
                sig_msg.raw_rssi = p['raw_rssi']
                sig_msg.smoothed_rssi = p['smoothed_rssi']
                sig_msg.variance = p['variance']
                sig_msg.std_dev = p['std_dev']
                sig_msg.change_rate = p['change_rate']
                sig_msg.dominant_frequency = p['dominant_frequency']
                sig_msg.spectral_energy = p['spectral_energy']
                sig_msg.z_score = p.get('z_score', 0.0)
                sig_msg.is_anomaly = p.get('is_anomaly', False)
                sig_msg.motion_confidence = p.get('motion_confidence', 0.0)
                sig_msg.entropy = p.get('entropy', 0.0)
                sig_msg.cross_correlation = p.get('cross_correlation', 0.0)
                sig_msg.is_fresh = bool(p.get('is_fresh', True))
                sig_msg.effective_sample_rate_hz = float(p.get('effective_sample_rate_hz', 0.0))
                sig_msg.frequency_available = bool(p.get('frequency_available', False))
                sig_msg.baseline_rssi = float(p.get('baseline_rssi', p['raw_rssi']))
                sig_msg.baseline_delta = float(p.get('baseline_delta', 0.0))
                sig_msg.noise_floor_var = float(p.get('noise_floor_var', 0.25))
                sig_msg.disturbance_label = str(p.get('disturbance_label', 'STABLE'))
                sig_msg.attenuation_score = float(p.get('attenuation_score', 0.0))
                sig_msg.fft_magnitudes.extend(p['fft_magnitudes'])
                sig_msg.fft_frequencies.extend(p['fft_frequencies'])

            for e in events:
                evt_msg = result.events.add()
                evt_msg.event_id = f"evt_{uuid.uuid4().hex}"
                evt_msg.timestamp.GetCurrentTime()
                evt_msg.event_type = pb2.MOVEMENT
                evt_msg.confidence = e['confidence']
                evt_msg.description = e['description']
                bssid_list = e.get('affected_bssids', [])
                evt_msg.affected_ap_count = len(bssid_list) if bssid_list else len(processed)
                evt_msg.affected_bssids.extend(bssid_list)
                evt_msg.duration_ms = int(e.get('duration_ms', 0))
                evt_msg.average_variance = float(
                    sum(p['variance'] for p in processed) / max(1, len(processed))
                )

            for z in spatial_state['zones']:
                zone_msg = result.zones.add()
                zone_msg.zone_id = z['zone_id']
                zone_msg.name = z['name']
                zone_msg.x = z['x']
                zone_msg.y = z['y']
                zone_msg.radius = z['radius']
                zone_msg.occupancy_confidence = z['occupancy_confidence']
                zone_msg.motion_confidence = z['motion_confidence']
                zone_msg.color = z['color']
                zone_msg.uncertainty = float(z.get('uncertainty', 1.0))
                zone_msg.is_uncertain = bool(z.get('is_uncertain', True))
                zone_msg.status_label = str(z.get('status_label', 'LOCATION UNCERTAIN'))
                zone_msg.intensity = float(z.get('intensity', z['motion_confidence']))
                zone_msg.supporting_ap_count = int(z.get('supporting_ap_count', 0))

            for d in disturbances:
                d_msg = result.disturbances.add()
                d_msg.id = d['id']
                d_msg.bssid = d['bssid']
                d_msg.label = d['label']
                d_msg.x = d['x']
                d_msg.y = d['y']
                d_msg.score = d['score']
                d_msg.attenuation_db = d['attenuation_db']
                d_msg.supporting_ap_count = d['supporting_ap_count']
                d_msg.is_persistent = d['is_persistent']
                d_msg.duration_ms = d['duration_ms']
                d_msg.is_uncertain = d['is_uncertain']

            return result

    def StreamProcess(self, request_iterator, context):
        for batch in request_iterator:
            yield self.ProcessBatch(batch, context)


def serve():
    cfg_path = Path(__file__).resolve().parent / 'config.yaml'
    try:
        with open(cfg_path, 'r', encoding='utf-8') as f:
            raw_config = yaml.safe_load(f) or {}
    except FileNotFoundError:
        raw_config = {'server_port': 5051, 'sample_rate_hz': 0.5}
    except Exception as ex:
        logger.warning("Failed to parse %s (%s); using safe defaults.", cfg_path, ex)
        raw_config = {'server_port': 5051, 'sample_rate_hz': 0.5}

    config, _ = validate_config(raw_config)

    server = grpc.server(futures.ThreadPoolExecutor(max_workers=10))
    pb2_grpc.add_SignalProcessorServiceServicer_to_server(SignalProcessorService(config), server)
    port = config.get('server_port', 5051)
    # Bind both IPv4 and IPv6 loopback so Windows 'localhost' (::1 first) always connects locally.
    server.add_insecure_port(f'127.0.0.1:{port}')
    try:
        server.add_insecure_port(f'[::1]:{port}')
    except Exception as ex:
        logger.debug("IPv6 loopback bind skipped: %s", ex)
    server.start()
    logger.info("Python Signal Processor started on loopback (127.0.0.1/[::1]):%s", port)
    try:
        server.wait_for_termination()
    except KeyboardInterrupt:
        server.stop(0)


if __name__ == '__main__':
    serve()
