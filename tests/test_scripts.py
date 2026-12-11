"""Exercise failure handling at the scripts' process and HTTP boundaries."""
import http.server
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import unittest

ROOT = Path(os.environ.get("PAD_SCRIPT_ROOT", Path(__file__).resolve().parents[1]))


class ScriptFailureTests(unittest.TestCase):
    def test_start_rejects_cluster_with_no_healthy_api(self):
        with tempfile.TemporaryDirectory() as directory:
            directory = Path(directory)
            for name, content in {
                "docker": "#!/bin/sh\nexit 0\n",
                "sleep": "#!/bin/sh\nexit 0\n",
                "curl": "#!/bin/sh\ncase \"$*\" in *health/service*) echo '[]';; *) echo '{}';; esac\n",
            }.items():
                executable = directory / name
                executable.write_text(content)
                executable.chmod(0o755)
            env = dict(os.environ, PATH=str(directory) + os.pathsep + os.environ["PATH"], STARTUP_TIMEOUT_SECONDS="1")
            result = subprocess.run(["bash", str(ROOT / "scripts/start.sh")], env=env,
                                    capture_output=True, text=True, timeout=10)
            self.assertNotEqual(0, result.returncode)
            self.assertNotIn("Clusterul este activ:", result.stdout)

    def test_seed_rejects_http_error_instead_of_claiming_success(self):
        class Failure(http.server.BaseHTTPRequestHandler):
            def do_POST(self):
                self.send_response(500)
                self.end_headers()
                self.wfile.write(b'{"error":"storage unavailable"}')
            do_PUT = do_POST
            do_GET = do_POST
            def log_message(self, *args):
                pass

        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Failure)
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            env = dict(os.environ, GATEWAY_URL=f"http://127.0.0.1:{server.server_port}")
            result = subprocess.run(["bash", str(ROOT / "scripts/seed.sh")], env=env,
                                    capture_output=True, text=True, timeout=10)
            self.assertNotEqual(0, result.returncode)
            self.assertNotIn("stocat pe Shard", result.stdout)
        finally:
            server.shutdown()
            server.server_close()
            worker.join()


if __name__ == "__main__":
    unittest.main(verbosity=2)
