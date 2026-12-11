#!/usr/bin/env python3
"""Regression checks against the real gateway, Consul, Redis and MongoDB stack."""
import json
import os
import unittest
import urllib.error
import urllib.request
import uuid

BASE = os.environ.get("GATEWAY_URL", "http://localhost:8000").rstrip("/")


def request(path, method="GET", payload=None, headers=None):
    req = urllib.request.Request(BASE + path, data=payload, method=method, headers=headers or {})
    try:
        response = urllib.request.urlopen(req, timeout=20)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        return response.status, response.headers, response.read()


class WarehouseIntegrationTests(unittest.TestCase):
    def path(self):
        return "/api/sales?verification=" + uuid.uuid4().hex

    def test_00_redis_cache_returns_hits_with_an_expiring_entry(self):
        path = self.path()
        status, headers, first = request(path)
        self.assertEqual(200, status)
        self.assertEqual("MISS", headers.get("X-Cache"))
        status, headers, second = request(path)
        self.assertEqual(200, status)
        self.assertEqual("HIT", headers.get("X-Cache"))
        self.assertGreater(int(headers["X-Cache-TTL"]), 0)
        self.assertEqual(first, second)

    def test_01_public_header_cannot_hide_shards_or_contaminate_cache(self):
        status, _, body = request("/api/sales", headers={"Cache-Control": "no-cache"})
        self.assertEqual(200, status)
        expected = {item["id"] for item in json.loads(body)}
        self.assertGreaterEqual(len(expected), 3, "Run scripts/seed.sh first")
        path = self.path()
        for headers in ({"X-Internal-Shard-Hop": "true"}, {}):
            status, _, body = request(path, headers=headers)
            self.assertEqual(200, status)
            self.assertEqual(expected, {item["id"] for item in json.loads(body)})

    def test_02_weighted_accept_does_not_poison_xml_cache(self):
        path = self.path()
        status, headers, _ = request(path, headers={"Accept": "application/json, application/xml;q=0"})
        self.assertEqual(200, status)
        self.assertIn("application/json", headers["Content-Type"])
        for _ in range(2):
            status, headers, body = request(path, headers={"Accept": "application/xml"})
            self.assertEqual(200, status)
            self.assertIn("application/xml", headers["Content-Type"])
            self.assertTrue(body.startswith(b"<ArrayOfSaleRecord"))

    def test_03_put_ingests_and_cache_is_invalidated_before_write_response(self):
        item_id = "verification-" + uuid.uuid4().hex
        path = "/api/sales/" + item_id
        list_path = self.path()
        try:
            for _ in range(2):
                status, _, _ = request(list_path)
                self.assertEqual(200, status)
            payload = json.dumps({"quantity": 2, "unitPrice": 7, "product": "Verification"}).encode()
            status, _, _ = request(path, "PUT", payload, {"Content-Type": "application/json"})
            self.assertEqual(201, status)
            status, _, body = request(list_path)
            self.assertEqual(200, status)
            self.assertIn(item_id, {item["id"] for item in json.loads(body)})
            status, _, _ = request(path, "PUT", payload, {"Content-Type": "application/json"})
            self.assertEqual(200, status)
        finally:
            request(path, "DELETE")

    def test_04_json_and_xml_crud_and_duplicate_post(self):
        for fmt in ("json", "xml"):
            item_id = "verification-" + uuid.uuid4().hex
            path = "/api/sales/" + item_id
            headers = {"Content-Type": "application/" + fmt, "Accept": "application/" + fmt}
            payload = (json.dumps({"id": item_id, "quantity": 2, "unitPrice": 7}).encode() if fmt == "json"
                       else f"<SaleRecord><Id>{item_id}</Id><Quantity>2</Quantity><UnitPrice>7</UnitPrice></SaleRecord>".encode())
            try:
                status, _, _ = request("/api/sales", "POST", payload, headers)
                self.assertEqual(201, status)
                status, _, _ = request("/api/sales", "POST", payload, headers)
                self.assertEqual(409, status)
                status, response_headers, _ = request(path, headers=headers)
                self.assertEqual(200, status)
                self.assertIn(fmt, response_headers["Content-Type"])
                status, _, _ = request(path, "PUT", payload, headers)
                self.assertEqual(200, status)
            finally:
                request(path, "DELETE")
            self.assertEqual(404, request(path)[0])

    def test_05_slow_api_fails_over_without_blocking_healthy_nodes(self):
        failovers = 0
        for _ in range(6):
            status, headers, _ = request("/api/sales/reports", headers={
                "Cache-Control": "no-cache", "X-Simulate-Fail-Node": os.environ.get("FAIL_NODE_ID", "api-1"),
                "X-Simulate-Delay-Ms": "4000"})
            self.assertEqual(200, status)
            failovers += bool(headers.get("X-Failover-From"))
        self.assertGreater(failovers, 0, "Expected at least one rerouted request")
        self.assertEqual(200, request("/api/sales", headers={"Cache-Control": "no-cache"})[0])


if __name__ == "__main__":
    unittest.main(verbosity=2)
