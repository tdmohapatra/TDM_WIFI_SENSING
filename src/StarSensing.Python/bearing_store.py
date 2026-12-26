"""Load calibrated router bearings from SQL (RouterBearings + MapSettings)."""

from __future__ import annotations

import logging
import os
import re
import threading
import time

from map_geometry import DEFAULT_MAP_RADIUS_M

logger = logging.getLogger(__name__)

DEFAULT_CS = (
    "Server=localhost;Database=StarSensing;Trusted_Connection=yes;"
    "TrustServerCertificate=yes;Encrypt=no;"
)


def resolve_connection_string(override: str | None = None) -> str:
    """Resolve and normalize .NET SqlClient 7.x or ODBC SQL Server connection strings for pyodbc."""
    raw = (
        override
        or os.environ.get("STAR_SENSING_CS")
        or os.environ.get("SQL_CONNECTION_STRING")
        or DEFAULT_CS
    ).strip()

    # Translate .NET SqlClient keyword names (with or without spaces) to ODBC equivalents.
    parts: list[str] = []
    for token in raw.split(";"):
        token = token.strip()
        if not token or "=" not in token:
            continue
        k, v = token.split("=", 1)
        key = re.sub(r"\s+", "", k).lower()
        val = v.strip()
        if key in ("datasource", "server"):
            parts.append(f"Server={val}")
        elif key in ("initialcatalog", "database"):
            parts.append(f"Database={val}")
        elif key in ("integratedsecurity", "trusted_connection"):
            yes = val.lower() in ("true", "yes", "sspi", "1")
            parts.append(f"Trusted_Connection={'yes' if yes else 'no'}")
        elif key in ("userid", "uid"):
            parts.append(f"UID={val}")
        elif key in ("password", "pwd"):
            parts.append(f"PWD={val}")
        elif key == "trustservercertificate":
            yes = val.lower() in ("true", "yes", "1")
            parts.append(f"TrustServerCertificate={'yes' if yes else 'no'}")
        elif key == "encrypt":
            yes = val.lower() in ("true", "yes", "1", "mandatory", "strict")
            parts.append(f"Encrypt={'yes' if yes else 'no'}")
        elif key in ("connecttimeout", "connectiontimeout"):
            # pyodbc uses timeout= parameter on connect(), not this attribute.
            continue
        else:
            parts.append(f"{k.strip()}={val}")
    return ";".join(parts) + (";" if parts else "")


class BearingStore:
    def __init__(
        self,
        connection_string: str | None = None,
        refresh_interval_sec: float = 60.0,
        map_radius_m: float = DEFAULT_MAP_RADIUS_M,
    ):
        self._cs = resolve_connection_string(connection_string)
        self._refresh_interval = refresh_interval_sec
        self._map_radius_m = map_radius_m
        self._bearings: dict[str, float] = {}
        self._last_refresh = 0.0
        self._lock = threading.Lock()
        self.refresh(force=True)

    @property
    def map_radius_m(self) -> float:
        return self._map_radius_m

    @property
    def bearings(self) -> dict[str, float]:
        self.refresh()
        with self._lock:
            return dict(self._bearings)

    def refresh(self, force: bool = False) -> None:
        with self._lock:
            if not force and self._last_refresh > 0.0 and (time.monotonic() - self._last_refresh) < self._refresh_interval:
                return
            self._last_refresh = time.monotonic()

        try:
            import pyodbc  # type: ignore
        except ImportError:
            return

        cs = self._cs.strip()
        if "DRIVER=" not in cs.upper():
            cs = f"DRIVER={{ODBC Driver 17 for SQL Server}};{cs}"

        conn = None
        try:
            conn = pyodbc.connect(cs, timeout=2)
            cur = conn.cursor()
            bearings: dict[str, float] = {}
            cur.execute("SELECT Bssid, BearingDeg FROM dbo.RouterBearings;")
            for row in cur.fetchall():
                bearings[str(row[0]).upper()] = float(row[1])
            with self._lock:
                self._bearings = bearings
            if bearings:
                logger.debug("Loaded %d calibrated bearings from SQL.", len(bearings))
        except Exception as ex:
            logger.debug("Bearing refresh failed (keeping cached bearings): %s", ex)
        finally:
            if conn is not None:
                try:
                    conn.close()
                except Exception:
                    pass


def load_bearings_from_sql(connection_string: str | None = None) -> dict[str, float]:
    store = BearingStore(connection_string=connection_string, refresh_interval_sec=1e9)
    return store.bearings
