import time
import numpy as np


class AnomalyDetector:
    def __init__(self, max_tracked_bssids: int = 256):
        self.stats: dict[str, dict] = {}
        self.max_tracked_bssids = max(16, int(max_tracked_bssids))

    def _evict_if_needed(self) -> None:
        if len(self.stats) <= self.max_tracked_bssids:
            return
        oldest = min(self.stats.items(), key=lambda kv: kv[1]["last_seen"])[0]
        self.stats.pop(oldest, None)

    def detect_anomalies(self, processed_signals):
        now = time.time()
        for s in processed_signals:
            bssid = s["bssid"].upper()
            val = float(s["raw_rssi"])
            is_fresh = bool(s.get("is_fresh", True))

            stat = self.stats.get(bssid)
            if stat is None:
                if is_fresh:
                    self.stats[bssid] = {"mean": val, "std": 1.0, "last_seen": now}
                    self._evict_if_needed()
                s["z_score"] = 0.0
                s["is_anomaly"] = False
                continue

            if not is_fresh:
                s["z_score"] = float((val - stat["mean"]) / max(stat["std"], 0.25))
                s["is_anomaly"] = bool(abs(s["z_score"]) > 3.0)
                continue

            stat["last_seen"] = now
            prev_mean = stat["mean"]
            z = (val - prev_mean) / max(stat["std"], 0.25)

            # EMA with pre-update residual so variance is not underestimated.
            alpha = 0.1
            new_mean = (1.0 - alpha) * prev_mean + alpha * val
            stat["mean"] = new_mean
            stat["std"] = float(np.sqrt((1.0 - alpha) * stat["std"] ** 2 + alpha * (val - prev_mean) ** 2))

            s["z_score"] = float(z)
            s["is_anomaly"] = bool(abs(z) > 3.0)

        return processed_signals
