"""The layer for offline use on the Honua Server of the SDK conformance environment.

Reads and edits go straight to the server, so the request log of the proxy holds only the requests of the app.
"""

from __future__ import annotations

import json
import os
from pathlib import Path
import re
from typing import Any
from urllib.parse import urlencode
from urllib.request import Request, urlopen
import uuid

from platform_smoke_app import check

SERVICE_ID = "sdk_conformance"
LAYER_ID = 72007
READ_PAGE_SIZE = 1000
REPLICA_PAGE_PATH = "/geospatial.v1.FeatureService/DownloadReplicaPage"
QUERY_PATHS = ("/geospatial.v1.FeatureService/QueryFeatures", "/geospatial.v1.FeatureService/QueryFeaturesStream")
REST_PATH = re.compile(r"(?:^|/)(?:rest/services|sharing/rest|ogc)(?:/|$)|/(?:FeatureServer|MapServer)(?:/|$)", re.I)


def load_environment(path: str | None) -> dict[str, Any]:
    """The description that the conformance action leaves of the server it started."""
    if not path or not Path(path).is_file():
        raise SystemExit("::error::This check needs a running Honua Server. Set HONUA_SDK_CONFORMANCE_ENVIRONMENT "
                         "or --environment to the environment file of the SDK conformance action.")
    return json.loads(Path(path).read_text(encoding="utf-8"))


def environment_argument() -> dict[str, Any]:
    return {"default": os.environ.get("HONUA_SDK_CONFORMANCE_ENVIRONMENT"),
            "help": "Environment file of the SDK conformance action"}


def features_by_id(features: list[dict[str, Any]]) -> dict[int, dict[str, Any]]:
    return {
        attributes["objectid"]: {
            "objectId": attributes["objectid"],
            "globalId": attributes["globalid"],
            "name": attributes["name"],
            "status": attributes["status"],
            "amount": attributes["amount"],
            "hasGeometry": feature.get("geometry") is not None,
        }
        for feature in features
        for attributes in [feature["attributes"]]
    }


class ConformanceLayer:
    def __init__(self, environment: dict[str, Any]) -> None:
        self.server_image = environment["serverImage"]
        self.app_url = environment["proxyUrl"]
        self.api_key = environment["apiKey"]
        self._log_url = f"{environment['proxyControlUrl']}/log"
        self._layer_url = f"{environment['serverUrl'].rstrip('/')}/rest/services/{SERVICE_ID}/FeatureServer/{LAYER_ID}"

    def count(self) -> int:
        return self._query(returnCountOnly="true")["count"]

    def read_all(self) -> dict[int, dict[str, Any]]:
        features: list[dict[str, Any]] = []
        while True:
            page = self._query(outFields="*", returnGeometry="true", orderByFields="objectid",
                               resultOffset=len(features), resultRecordCount=READ_PAGE_SIZE)
            features += page["features"]
            if not page["features"] or not page.get("exceededTransferLimit"):
                break
        rows = features_by_id(features)
        check(len(rows) == len(features) == self.count(), "The read of the whole layer does not match its feature count")
        return rows

    def add_feature(self, name: str) -> int:
        feature = {
            "attributes": {"globalid": str(uuid.uuid4()), "name": name, "status": "added", "amount": 7},
            "geometry": {"x": -158.0123, "y": 21.3145, "spatialReference": {"wkid": 4326}},
        }
        return self._edit("adds", json.dumps([feature]), "addResults")

    def delete_feature(self, object_id: int) -> None:
        self._edit("deletes", str(object_id), "deleteResults")

    def clear_request_log(self) -> None:
        self._send(Request(self._log_url, method="DELETE"))

    def request_log(self) -> list[dict[str, Any]]:
        return self._send(Request(self._log_url))

    def _query(self, **parameters: Any) -> dict[str, Any]:
        query = urlencode({"where": "1=1", "f": "json", **parameters})
        return self._send(self._layer_request(f"/query?{query}"))

    def _edit(self, operation: str, value: str, result_name: str) -> int:
        form = urlencode({"f": "json", operation: value, "forceWrite": "true"}).encode("utf-8")
        answer = self._send(self._layer_request("/applyEdits", form))
        results = answer.get(result_name) or []
        check(len(results) == 1 and results[0].get("success") is True, f"The server refused {operation}: {answer}")
        return int(results[0]["objectId"])

    def _layer_request(self, path: str, form: bytes | None = None) -> Request:
        return Request(self._layer_url + path, data=form, headers={"X-API-Key": self.api_key})

    @staticmethod
    def _send(request: Request) -> Any:
        with urlopen(request, timeout=30) as response:
            answer = json.load(response)
        check(not (isinstance(answer, dict) and "error" in answer), f"The server answered with an error: {answer}")
        return answer


def count_native_grpc_calls(log: list[dict[str, Any]], paths: tuple[str, ...]) -> int:
    """Count the calls to the paths. Fail when the app used REST or gRPC-Web, or when a call got no HTTP answer.

    The log does not hold the gRPC status. A call that fails there shows in the result of the app.
    """
    requests = [entry for entry in log if entry["event"] == "request"]
    calls = [entry for entry in requests if entry["path"] in paths]
    answers = {entry["sequence"]: entry for entry in log if entry["event"] == "response"}
    over_rest = [entry["path"] for entry in requests if REST_PATH.search(entry["path"])]
    check(not over_rest, f"The app used REST: {over_rest}")
    for call in calls:
        check("te" in call["headerNames"], f"The app did not use native gRPC: {call}")
        check(answers.get(call["sequence"], {}).get("status") == 200, f"The call has no HTTP 200 answer: {call}")
    return len(calls)
