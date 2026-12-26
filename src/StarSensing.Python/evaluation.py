"""Evaluation harness for STAR_SENSING labeled test sessions.

Keeps human ground-truth labels strictly separate from model predictions.
Supported session labels:
  - empty_room
  - person_walking
  - person_stationary
  - multiple_people_moving
  - door_open_close
  - furniture_movement
  - wifi_interference

Computes:
  - precision, recall, F1 score (binary motion vs. non-motion)
  - false alarms per hour
  - detection latency (ms)
  - multi-class confusion matrix
"""

from __future__ import annotations

import argparse
import csv
import json
from dataclasses import dataclass, field
from pathlib import Path

VALID_LABELS = (
    "empty_room",
    "person_walking",
    "person_stationary",
    "multiple_people_moving",
    "door_open_close",
    "furniture_movement",
    "wifi_interference",
)

MOTION_POSITIVE_LABELS = {
    "person_walking",
    "multiple_people_moving",
    "door_open_close",
    "furniture_movement",
}


@dataclass
class EvaluationSample:
    timestamp_ms: int
    ground_truth_label: str
    predicted_motion_active: bool
    predicted_confidence: float
    predicted_class: str = ""


@dataclass
class EvaluationReport:
    total_samples: int
    duration_hours: float
    tp: int
    fp: int
    tn: int
    fn: int
    precision: float
    recall: float
    f1: float
    false_alarms_per_hour: float
    mean_detection_latency_ms: float | None
    confusion_matrix: dict[str, dict[str, int]] = field(default_factory=dict)

    def to_dict(self) -> dict:
        return {
            "total_samples": self.total_samples,
            "duration_hours": round(self.duration_hours, 4),
            "tp": self.tp,
            "fp": self.fp,
            "tn": self.tn,
            "fn": self.fn,
            "precision": round(self.precision, 4),
            "recall": round(self.recall, 4),
            "f1": round(self.f1, 4),
            "false_alarms_per_hour": round(self.false_alarms_per_hour, 2),
            "mean_detection_latency_ms": (
                None if self.mean_detection_latency_ms is None else round(self.mean_detection_latency_ms, 1)
            ),
            "confusion_matrix": self.confusion_matrix,
        }


def evaluate_predictions(samples: list[EvaluationSample]) -> EvaluationReport:
    if not samples:
        return EvaluationReport(0, 0.0, 0, 0, 0, 0, 0.0, 0.0, 0.0, 0.0, None, {})

    ordered = sorted(samples, key=lambda s: s.timestamp_ms)
    tp = fp = tn = fn = 0
    false_alarm_events = 0
    prev_fp = False

    latencies: list[float] = []
    event_start_ms: int | None = None
    event_detected = False

    confusion: dict[str, dict[str, int]] = {}

    for s in ordered:
        label = s.ground_truth_label.strip().lower()
        if label not in VALID_LABELS:
            raise ValueError(f"Unsupported session label '{label}'. Valid: {VALID_LABELS}")
        is_positive = label in MOTION_POSITIVE_LABELS
        pred_pos = bool(s.predicted_motion_active)

        if is_positive and pred_pos:
            tp += 1
        elif (not is_positive) and pred_pos:
            fp += 1
        elif (not is_positive) and (not pred_pos):
            tn += 1
        else:
            fn += 1

        # Count false-alarm event transitions (not every frame of the same false alarm).
        curr_fp = (not is_positive) and pred_pos
        if curr_fp and not prev_fp:
            false_alarm_events += 1
        prev_fp = curr_fp

        # Measure detection latency per positive episode.
        if is_positive:
            if event_start_ms is None:
                event_start_ms = s.timestamp_ms
                event_detected = False
            if pred_pos and not event_detected:
                latencies.append(float(max(0, s.timestamp_ms - event_start_ms)))
                event_detected = True
        else:
            event_start_ms = None
            event_detected = False

        pred_bucket = s.predicted_class or ("motion" if pred_pos else "static")
        row = confusion.setdefault(label, {})
        row[pred_bucket] = row.get(pred_bucket, 0) + 1

    precision = tp / (tp + fp) if (tp + fp) > 0 else 0.0
    recall = tp / (tp + fn) if (tp + fn) > 0 else 0.0
    f1 = (2 * precision * recall / (precision + recall)) if (precision + recall) > 0 else 0.0

    # Sum active durations per gap-separated session (gap > 60 s) so disjoint holdout
    # sessions recorded hours/days apart never dilute false_alarms_per_hour.
    active_ms = 0
    for i in range(1, len(ordered)):
        dt = ordered[i].timestamp_ms - ordered[i - 1].timestamp_ms
        if 0 < dt <= 60_000:
            active_ms += dt
    duration_hours = active_ms / 3_600_000.0
    fa_per_hour = false_alarm_events / duration_hours if duration_hours > 1e-6 else float(false_alarm_events)
    mean_latency = (sum(latencies) / len(latencies)) if latencies else None

    return EvaluationReport(
        total_samples=len(ordered),
        duration_hours=duration_hours,
        tp=tp,
        fp=fp,
        tn=tn,
        fn=fn,
        precision=precision,
        recall=recall,
        f1=f1,
        false_alarms_per_hour=fa_per_hour,
        mean_detection_latency_ms=mean_latency,
        confusion_matrix=confusion,
    )


def load_samples_csv(path: str | Path) -> list[EvaluationSample]:
    samples: list[EvaluationSample] = []
    with open(path, "r", encoding="utf-8", newline="") as f:
        reader = csv.DictReader(f)
        for row in reader:
            label = row["ground_truth_label"].strip().lower()
            if label not in VALID_LABELS:
                raise ValueError(f"Unsupported session label '{label}'. Valid: {VALID_LABELS}")
            samples.append(EvaluationSample(
                timestamp_ms=int(row["timestamp_ms"]),
                ground_truth_label=label,
                predicted_motion_active=row["predicted_motion_active"].strip().lower() in ("1", "true", "yes"),
                predicted_confidence=float(row.get("predicted_confidence", 0.0) or 0.0),
                predicted_class=row.get("predicted_class", "").strip(),
            ))
    return samples


def main() -> None:
    parser = argparse.ArgumentParser(description="Evaluate STAR_SENSING predictions against labeled sessions.")
    parser.add_argument("csv_path", help="CSV with timestamp_ms,ground_truth_label,predicted_motion_active,predicted_confidence")
    args = parser.parse_args()
    report = evaluate_predictions(load_samples_csv(args.csv_path))
    print(json.dumps(report.to_dict(), indent=2))


if __name__ == "__main__":
    main()
