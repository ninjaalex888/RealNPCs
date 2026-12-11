"""Tests for fluctlight/fluctlight_bridge.py against a real FluctlightDB brain.

    pip install fluctlightdb fluctlightdb-native
    python -m unittest discover -s tests/fluctlight -v
"""
import http.client
import json
import os
import re
import socket
import subprocess
import sys
import tempfile
import threading
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "..", "fluctlight"))
import fluctlight_bridge as fb  # noqa: E402

try:
    import fluctlightdb.brain  # noqa: F401
    HAVE_DB = True
except Exception:  # pragma: no cover
    HAVE_DB = False


BRIDGE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "fluctlight", "fluctlight_bridge.py")


def item(person, text, kind="brawl", at=1000, strength=60, h=1):
    return {"person": person, "text": text, "kind": kind, "at": at, "strength": strength, "h": h}


class Running:
    """A bridge on a free loopback port over a brain folder, in a thread."""

    def __init__(self, path):
        self.archive = fb.Archive.open(path)
        self.httpd = fb.serve(self.archive, "127.0.0.1", 0, quiet=True)
        self.port = self.httpd.server_address[1]
        self.t = threading.Thread(target=self.httpd.serve_forever, daemon=True)
        self.t.start()

    def call(self, method, path, body=None, headers=None):
        c = http.client.HTTPConnection("127.0.0.1", self.port, timeout=10)
        raw = body if isinstance(body, (bytes, str)) else json.dumps(body or {})
        c.request(method, path, body=raw if method == "POST" else None, headers=headers or {})
        r = c.getresponse()
        data = r.read()
        c.close()
        return r.status, (json.loads(data) if data else {})

    def stop(self):
        self.httpd.shutdown()
        self.httpd.server_close()
        self.archive.checkpoint()


class ProcessTests(unittest.TestCase):
    """The real command line, in its own process: what the .cmd launcher runs. Killed hard between runs: no clean shutdown."""

    def start(self, data):
        p = subprocess.Popen([sys.executable, BRIDGE, "--port", "0", "--data", data], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        line = p.stdout.readline()
        m = re.search(r"http://127\.0\.0\.1:(\d+)", line)
        if not m:
            p.kill()
            self.fail("no listening line: %r %s" % (line, p.stderr.read()))
        return p, int(m.group(1))

    @staticmethod
    def reap(p):
        p.kill()
        p.wait()
        p.stdout.close()
        p.stderr.close()

    def call(self, port, path, body):
        c = http.client.HTTPConnection("127.0.0.1", port, timeout=20)
        c.request("POST", path, body=json.dumps(body))
        r = c.getresponse()
        out = json.loads(r.read())
        c.close()
        return out

    @unittest.skipUnless(HAVE_DB, "fluctlightdb not installed")
    def test_memories_survive_the_process_being_killed(self):
        data = tempfile.mkdtemp(prefix="realnpcs-brain-")
        p, port = self.start(data)
        try:
            self.assertEqual(self.call(port, "/remember", {"items": [item("abe", "Abe saw Earl rob the Valentine bank", h=7)]})["stored"], 1)
        finally:
            self.reap(p)
        p, port = self.start(data)
        try:
            rec = self.call(port, "/recall", {"person": "abe", "cue": "Earl bank"})
            self.assertEqual([m["h"] for m in rec["memories"]], [7])
            self.assertEqual(self.call(port, "/remember", {"items": [item("abe", "Abe saw Earl rob the Valentine bank", h=7)]})["duplicates"], 1)
        finally:
            self.reap(p)


class ContextTests(unittest.TestCase):
    def test_round_trip_and_bad_input(self):
        ctx = fb.make_context("brawl|x", 4242, 99)
        self.assertEqual(fb.parse_context(ctx), {"kind": "brawl/x", "at": 4242, "h": 99})
        self.assertIsNone(fb.parse_context("api"))
        self.assertIsNone(fb.parse_context("realnpcs|k|notanint|1"))
        self.assertIsNone(fb.parse_context(None))

    def test_refuses_to_listen_off_loopback(self):
        with self.assertRaises(SystemExit):
            fb.serve(None, "0.0.0.0", 0)


@unittest.skipUnless(HAVE_DB, "fluctlightdb not installed")
class BridgeTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp(prefix="realnpcs-brain-")
        self.b = Running(self.dir)

    def tearDown(self):
        self.b.stop()

    def test_health(self):
        self.assertEqual(self.b.call("GET", "/health")[0], 200)

    def test_remember_then_recall_by_association(self):
        code, rep = self.b.call("POST", "/remember", {"items": [
            item("abe", "a brawl involving Earl and Hollis in Valentine, outside the saloon; Abe saw it", h=11),
            item("abe", "a quiet supper with Mary in Rhodes; Abe was there", kind="warmth", h=12),
        ]})
        self.assertEqual((code, rep["stored"]), (200, 2))
        code, rep = self.b.call("POST", "/recall", {"person": "abe", "cue": "Earl Valentine", "limit": 2})
        self.assertEqual(code, 200)
        top = rep["memories"][0]
        self.assertIn("Earl and Hollis", top["text"])
        self.assertEqual((top["kind"], top["at"], top["h"]), ("brawl", 1000, 11))

    def test_one_person_never_reads_another(self):
        self.b.call("POST", "/remember", {"items": [
            item("abe", "Abe saw Earl rob the Valentine bank", h=1),
            item("bess", "Bess heard Earl is courting in Valentine", h=2),
        ]})
        for person, needle in (("abe", "rob"), ("bess", "courting")):
            _, rep = self.b.call("POST", "/recall", {"person": person, "cue": "Earl Valentine", "limit": 5})
            self.assertTrue(rep["memories"], person)
            for m in rep["memories"]:
                self.assertIn(needle, m["text"])
        _, rep = self.b.call("POST", "/recall", {"person": "nobody", "cue": "Earl Valentine"})
        self.assertEqual(rep["memories"], [])

    def test_same_memory_twice_is_stored_once(self):
        one = {"items": [item("abe", "Abe saw Earl rob the Valentine bank", h=5)]}
        self.assertEqual(self.b.call("POST", "/remember", one)[1]["stored"], 1)
        rep = self.b.call("POST", "/remember", one)[1]
        self.assertEqual((rep["stored"], rep["duplicates"]), (0, 1))

    def test_same_memory_sent_again_by_a_later_session_is_stored_once(self):
        one = {"items": [item("abe", "Abe saw Earl rob the Valentine bank", h=5)]}
        self.b.call("POST", "/remember", one)
        self.b.archive._seen.clear()        # a new run knows nothing in memory: the brain itself is asked
        rep = self.b.call("POST", "/remember", one)[1]
        self.assertEqual((rep["stored"], rep["duplicates"]), (0, 1))
        _, rec = self.b.call("POST", "/recall", {"person": "abe", "cue": "Earl bank", "limit": 5})
        self.assertEqual(len(rec["memories"]), 1)

    def test_bad_requests_are_refused_not_crashed(self):
        self.assertEqual(self.b.call("POST", "/remember", "{nope")[0], 400)
        self.assertEqual(self.b.call("POST", "/remember", {"items": "x"})[0], 400)
        self.assertEqual(self.b.call("POST", "/nothing", {})[0], 404)
        self.assertEqual(self.b.call("POST", "/remember", {"items": [{"person": "", "text": "x"}, 5]})[1]["rejected"], 1)
        self.assertEqual(self.b.call("POST", "/recall", {"person": "abe", "cue": ""})[1]["memories"], [])
        # a body over the limit is refused on its declared length, before any of it is read
        s = socket.create_connection(("127.0.0.1", self.b.port), timeout=10)
        s.sendall(("POST /remember HTTP/1.1\r\nHost: x\r\nContent-Length: %d\r\n\r\n" % (fb.MAX_BODY + 10)).encode())
        self.assertIn(b" 413 ", s.recv(200).split(b"\r\n")[0])
        s.close()
        self.assertEqual(self.b.call("GET", "/health")[0], 200)   # still up

    def test_browser_requests_are_refused(self):
        self.assertEqual(self.b.call("GET", "/health", headers={"Origin": "https://evil.example"})[0], 403)
        self.assertEqual(self.b.call("POST", "/recall", {"person": "abe", "cue": "x"}, headers={"Origin": "https://evil.example"})[0], 403)

    def test_sleep(self):
        self.b.call("POST", "/remember", {"items": [item("abe", "Abe saw Earl rob the Valentine bank", h=1)]})
        code, rep = self.b.call("POST", "/sleep")
        self.assertEqual(code, 200)
        self.assertIsInstance(rep, dict)


if __name__ == "__main__":
    unittest.main()
