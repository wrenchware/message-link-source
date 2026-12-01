# Copyright (c) 2026 Wrenchware. MIT License; see LICENSE.
"""Self-test for the report client, standard library only. The server image's build runs it, so an image never ships
Python files that don't work.

    python3 integrations/hermes-messagelink/tests/selftest.py

It checks that every Python file in the folder compiles, that connection codes are read and refused by their rules,
that a file's upload body is laid out as the server reads it and a file that can't be sent is refused before connecting,
that a download's bad id is refused before connecting and its name is cleaned and never takes another file's, and, with the openssl command to make a throwaway certificate, that a certificate other than the pinned one is refused
with no request byte sent, the pinned one delivers, a lost answer is reported as uncertain, and a file is streamed with
its length given. Without openssl those
are skipped locally, but fail the run in GitHub Actions (GITHUB_ACTIONS=true) or with MESSAGELINK_SELFTEST_REQUIRE_TLS=1,
so the image's build can't pass without them. It is not part of either download.
"""

import base64
import hashlib
import json
import os
import pathlib
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest import mock

FOLDER = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, FOLDER)

import mlreport_client as client  # noqa: E402

# Made up for the test: never a real server's token.
TOKEN = "mlr1_" + "A" * 43


def tls_required():
    """True where the TLS checks must run: GitHub Actions, or when asked for."""
    return os.environ.get("GITHUB_ACTIONS") == "true" or os.environ.get("MESSAGELINK_SELFTEST_REQUIRE_TLS") == "1"


def make_code(url, pin, token=TOKEN, version=1):
    data = json.dumps({"v": version, "url": url, "sha256": pin, "token": token}).encode("utf-8")
    return "mlrc1." + base64.urlsafe_b64encode(data).decode("ascii").rstrip("=")


class Compiles(unittest.TestCase):
    def test_python_version(self):
        self.assertGreaterEqual(sys.version_info[:2], (3, 10))

    def test_every_file_compiles(self):
        names = [name for name in os.listdir(FOLDER) if name.endswith(".py") or name == "ml-report"]
        self.assertTrue({"ml-report", "mlreport_client.py", "adapter.py", "__init__.py"} <= set(names))
        for name in names:
            with open(os.path.join(FOLDER, name), encoding="utf-8") as file:
                compile(file.read(), name, "exec")


class Codes(unittest.TestCase):
    PIN = "0" * 64
    URL = "https://192.168.1.20:8787/v1/reports"

    def test_a_good_code(self):
        parts, pin, token = client.read_code(make_code(self.URL, self.PIN))
        self.assertEqual((parts.hostname, parts.port, pin, token), ("192.168.1.20", 8787, self.PIN, TOKEN))

    def test_malformed_codes(self):
        cases = {
            "version": make_code(self.URL, self.PIN, version=2),
            "http": make_code("http://192.168.1.20:8787/v1/reports", self.PIN),
            "path": make_code("https://192.168.1.20:8787/v1/reports/x", self.PIN),
            "userinfo": make_code("https://user@192.168.1.20:8787/v1/reports", self.PIN),
            "query": make_code(self.URL + "?a=1", self.PIN),
            "fragment": make_code(self.URL + "#x", self.PIN),
            "short pin": make_code(self.URL, self.PIN[:63]),
            "uppercase pin": make_code(self.URL, "A" * 64),
            "short token": make_code(self.URL, self.PIN, TOKEN[:-1]),
            "padding": make_code(self.URL, self.PIN) + "=",
            "prefix": make_code(self.URL, self.PIN).replace("mlrc1.", "mlrc2."),
            "empty": "",
        }
        for name, code in cases.items():
            with self.subTest(name):
                with self.assertRaises(client.CodeError):
                    client.read_code(code)

    def test_text_limits(self):
        code = make_code(self.URL, self.PIN)
        with self.assertRaises(client.RefusedError):
            client.send(code, "x" * (client.MAX_TEXT + 1), timeout=1)
        # Counted as the server counts, in UTF-16 units.
        with self.assertRaises(client.RefusedError):
            client.send(code, "\U0001F600" * (client.MAX_TEXT // 2 + 1), timeout=1)


class Files(unittest.TestCase):
    """The file upload's body and the refusals made before connecting, against a listener that must never be reached."""

    def setUp(self):
        self.folder = tempfile.mkdtemp()
        self.listener = socket.create_server(("127.0.0.1", 0))
        self.listener.settimeout(0.2)
        self.code = make_code("https://127.0.0.1:%d/v1/reports" % self.listener.getsockname()[1], "0" * 64)

    def tearDown(self):
        self.listener.close()
        shutil.rmtree(self.folder, ignore_errors=True)

    def write(self, name, data):
        path = os.path.join(self.folder, name)
        with open(path, "wb") as file:
            file.write(data)
        return path

    def assert_not_reached(self):
        with self.assertRaises(socket.timeout):
            self.listener.accept()[0].close()

    def test_the_body(self):
        boundary = b"MessageLink-test"
        head, tail = client._multipart(boundary, "Résumé ✓".encode("utf-8"), "rapport été 😀.pdf", "application/pdf")
        path = self.write("x.pdf", b"%PDF-1.7 bytes")
        with open(path, "rb") as file:
            body = b"".join(client._stream(head, file, 14, tail))
        self.assertEqual(body, (
            b"--MessageLink-test\r\nContent-Disposition: form-data; name=\"caption\"\r\n"
            b"Content-Type: text/plain; charset=utf-8\r\n\r\n" + "Résumé ✓".encode("utf-8") + b"\r\n"
            b"--MessageLink-test\r\nContent-Disposition: form-data; name=\"file\"; "
            b"filename*=UTF-8''rapport%20%C3%A9t%C3%A9%20%F0%9F%98%80.pdf\r\nContent-Type: application/pdf\r\n\r\n"
            b"%PDF-1.7 bytes\r\n--MessageLink-test--\r\n"))
        # No caption: the file part alone.
        head, _ = client._multipart(boundary, None, "a.txt", "text/plain")
        self.assertTrue(head.startswith(b"--MessageLink-test\r\nContent-Disposition: form-data; name=\"file\""))

    def test_types_and_names(self):
        self.assertEqual(client._content_type("a.pdf"), "application/pdf")
        self.assertEqual(client._content_type("a.unknownext"), "application/octet-stream")
        self.assertEqual(client._content_type("a.tar.gz"), "application/gzip")
        self.assertEqual(client._base_name("/srv/hermes/out/a.pdf"), "a.pdf")
        self.assertEqual(client._base_name("C:\\out\\a.pdf"), "a.pdf")

    def test_a_file_that_shrinks_stops_short(self):
        path = self.write("x.bin", b"abc")
        with open(path, "rb") as file:
            with self.assertRaises(client.RefusedError):
                b"".join(client._stream(b"", file, 10, b""))

    def test_refused_before_connecting(self):
        empty = self.write("empty.txt", b"")
        large = os.path.join(self.folder, "large.bin")
        with open(large, "wb") as file:
            file.truncate(client.MAX_FILE + 1)
        fine = self.write("fine.txt", b"x")
        cases = {
            "missing": (client.RefusedError, dict(path=os.path.join(self.folder, "none.txt"))),
            "folder": (client.RefusedError, dict(path=self.folder)),
            "empty": (client.RefusedError, dict(path=empty)),
            "over 100 MB": (client.TooLargeError, dict(path=large)),
            "long caption": (client.RefusedError, dict(path=fine, caption="x" * (client.MAX_TEXT + 1))),
            "bad key": (client.CodeError, dict(path=fine, key="has space")),
        }
        for name, (error, kwargs) in cases.items():
            with self.subTest(name):
                with self.assertRaises(error) as caught:
                    client.send_file(self.code, timeout=1, **kwargs)
                self.assertNotIn(self.folder, str(caught.exception))
                self.assert_not_reached()
        self.assertEqual(client.exit_code(client.TooLargeError("x")), 1)
        self.assertEqual(client.exit_code(client.SpaceFullError("x")), 1)
        # At exactly 100 MB the file is allowed.
        with open(large, "r+b") as file:
            file.truncate(client.MAX_FILE)
        self.assertEqual(client.check_file(large), client.MAX_FILE)


class Downloads(unittest.TestCase):
    """ml-report --get's local half: a bad id refused before connecting, and the name a download is saved under."""

    def setUp(self):
        self.folder = tempfile.mkdtemp()
        self.listener = socket.create_server(("127.0.0.1", 0))
        self.listener.settimeout(0.2)
        self.code = make_code("https://127.0.0.1:%d/v1/reports" % self.listener.getsockname()[1], "0" * 64)

    def tearDown(self):
        self.listener.close()
        shutil.rmtree(self.folder, ignore_errors=True)

    def test_a_bad_id_is_refused_before_connecting(self):
        for file_id in ("", "0" * 31, "0" * 33, "A" * 32, "g" * 32, "../" + "0" * 29, "0" * 31 + "\n", None):
            with self.subTest(repr(file_id)):
                with self.assertRaises(client.SetupError) as caught:
                    client.fetch_file(self.code, file_id, self.folder, timeout=1)
                self.assertEqual(client.exit_code(caught.exception), 2)
                with self.assertRaises(socket.timeout):
                    self.listener.accept()[0].close()
        self.assertEqual(os.listdir(self.folder), [])
        client.check_file_id("0123456789abcdef" * 2)

    def test_the_name_is_cleaned(self):
        cases = {
            "report.pdf": "report.pdf",
            "rapport été 😀.pdf": "rapport été 😀.pdf",
            "../../etc/passwd": "passwd",
            "C:\\Users\\x\\a.txt": "a.txt",
            "a\x00b\x1fc\x7f\x85.txt": "abc.txt",
            "line\u2028break.txt": "linebreak.txt",
            "invoice\u202efdp.exe": "invoicefdp.exe",
            "\u2066x\u2069.txt": "x.txt",
            "  spaced.txt  ": "spaced.txt",
            "": "file",
            ".": "file",
            "..": "file",
            "dir/..": "file",
            "\x01\x02": "file",
        }
        for given, expected in cases.items():
            with self.subTest(repr(given)):
                self.assertEqual(client._clean_name(given), expected)
        long = client._clean_name("x" * 300 + ".pdf")
        self.assertTrue(long.endswith(".pdf") and len(long.encode("utf-8")) <= 200)
        self.assertLessEqual(len(client._clean_name("é" * 300).encode("utf-8")), 200)

    def test_the_name_from_the_header(self):
        self.assertEqual(client._disposition_name("attachment; filename=\"a.pdf\"; filename*=UTF-8''%C3%A9t%C3%A9.pdf"), "été.pdf")
        self.assertEqual(client._disposition_name("attachment; filename*=utf-8''a%20b.txt"), "a b.txt")
        self.assertEqual(client._disposition_name('attachment; filename="say \\"hi\\".txt"'), 'say "hi".txt')
        self.assertEqual(client._disposition_name("attachment; filename=plain.txt"), "plain.txt")
        self.assertEqual(client._disposition_name("attachment; filename*=UTF-8''%FF.txt; filename=fallback.txt"), "fallback.txt")
        self.assertEqual(client._disposition_name("attachment"), "")
        self.assertEqual(client._disposition_name(None), "")

    def test_never_over_another_file(self):
        def download(data):
            handle, temporary = tempfile.mkstemp(dir=self.folder, suffix=".part")
            with os.fdopen(handle, "wb") as file:
                file.write(data)
            return str(client._place(pathlib.Path(temporary), pathlib.Path(self.folder), "notes.tar.gz"))

        first, second, third = download(b"1"), download(b"2"), download(b"3")
        os.mkdir(os.path.join(self.folder, "notes.tar (4).gz"))
        fifth = download(b"5")
        self.assertEqual([os.path.basename(path) for path in (first, second, third, fifth)],
                         ["notes.tar.gz", "notes.tar (2).gz", "notes.tar (3).gz", "notes.tar (5).gz"])
        for path, data in ((first, b"1"), (second, b"2"), (third, b"3"), (fifth, b"5")):
            with open(path, "rb") as file:
                self.assertEqual(file.read(), data)
        self.assertFalse([name for name in os.listdir(self.folder) if name.endswith(".part")])
        self.assertEqual(list(client._free_names("README"))[:3], ["README", "README (2)", "README (3)"])
        self.assertEqual(list(client._free_names(".profile"))[1], ".profile (2)")
        self.assertEqual(list(client._free_names("a.b.pdf"))[1], "a.b (2).pdf")

    def test_never_over_another_file_without_hard_links(self):
        existing = os.path.join(self.folder, "a.txt")
        with open(existing, "wb") as file:
            file.write(b"mine")
        handle, temporary = tempfile.mkstemp(dir=self.folder, suffix=".part")
        with os.fdopen(handle, "wb") as file:
            file.write(b"download")
        with mock.patch.object(pathlib.Path, "hardlink_to", side_effect=PermissionError("no links here")):
            placed = client._place(pathlib.Path(temporary), pathlib.Path(self.folder), "a.txt")
        self.assertEqual(os.path.basename(placed), "a (2).txt")
        with open(existing, "rb") as file:
            self.assertEqual(file.read(), b"mine")
        with open(placed, "rb") as file:
            self.assertEqual(file.read(), b"download")
        self.assertFalse(os.path.exists(temporary))

    def test_windows_device_names(self):
        cases = {"CON .pdf": "_CON .pdf", "con.txt": "_con.txt", "conin$": "_conin$", "CONOUT$.log": "_CONOUT$.log",
                 "nul.tar.gz": "_nul.tar.gz", "COM1": "_COM1", "console.txt": "console.txt", "auxiliary.md": "auxiliary.md"}
        with mock.patch.object(client.sys, "platform", "win32"):
            for given, expected in cases.items():
                with self.subTest(given):
                    self.assertEqual(client._clean_name(given), expected)


class Deadline(unittest.TestCase):
    """A file still being sent at its deadline stops short, so it is never stored; before then it streams whole."""

    def test_past_deadline_stops_the_body(self):
        import io
        import time
        body = iter(client._stream(b"head", io.BytesIO(b"x" * 10), 10, b"tail", deadline=time.monotonic() - 1))
        with self.assertRaises(client.RefusedError):
            next(body)

    def test_within_deadline_streams_whole(self):
        import io
        import time
        body = client._stream(b"head", io.BytesIO(b"x" * 10), 10, b"tail", deadline=time.monotonic() + 60)
        self.assertEqual(b"".join(body), b"head" + b"x" * 10 + b"tail")


class _Server:
    """A TLS server on 127.0.0.1 that answers every request 202 (or, with answer=False, closes without answering),
    counting what clients write after the handshake."""

    def __init__(self, certificate, key, answer=True):
        self.answer = answer
        self.context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        self.context.load_cert_chain(certificate, key)
        self.listener = socket.create_server(("127.0.0.1", 0))
        self.port = self.listener.getsockname()[1]
        self.received = 0
        self.requests = []
        self.served = threading.Event()
        self.thread = threading.Thread(target=self._serve, daemon=True)
        self.thread.start()

    def _serve(self):
        while True:
            try:
                raw, _ = self.listener.accept()
            except OSError:
                return
            raw.settimeout(3)
            try:
                with self.context.wrap_socket(raw, server_side=True) as tls:
                    data = b""
                    # The whole request, head and body, before answering: closing on unread bytes resets the connection.
                    while b"\r\n\r\n" not in data or len(data) < self._length(data):
                        chunk = tls.recv(4096)
                        if not chunk:
                            break
                        data += chunk
                        self.received += len(chunk)
                    self.requests.append(data)
                    if data and self.answer:
                        body = b'{"id":"m-1","status":"delivered"}'
                        tls.sendall(b"HTTP/1.1 202 Accepted\r\nContent-Type: application/json\r\nContent-Length: "
                                    + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)
            except (OSError, ssl.SSLError):
                pass
            finally:
                self.served.set()

    @staticmethod
    def _length(data):
        """The full request's length in bytes, once its head is in."""
        head, _, _ = data.partition(b"\r\n\r\n")
        for line in head.split(b"\r\n")[1:]:
            name, _, value = line.partition(b":")
            if name.strip().lower() == b"content-length":
                return len(head) + 4 + int(value.strip())
        return len(head) + 4

    def close(self):
        self.listener.close()


class Pinning(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if shutil.which("openssl") is None:
            if tls_required():
                raise RuntimeError("the openssl command is required here to make a throwaway certificate, and none was found")
            raise unittest.SkipTest("no openssl command to make a throwaway certificate")
        cls.folder = tempfile.mkdtemp()
        cls.certificate = os.path.join(cls.folder, "cert.pem")
        cls.key = os.path.join(cls.folder, "key.pem")
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", cls.key,
                        "-out", cls.certificate, "-days", "2", "-subj", "/CN=selftest"],
                       check=True, capture_output=True, timeout=60)
        with open(cls.certificate, encoding="ascii") as file:
            der = ssl.PEM_cert_to_DER_cert(file.read())
        cls.pin = hashlib.sha256(der).hexdigest()

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.folder, ignore_errors=True)

    def setUp(self):
        self.server = _Server(self.certificate, self.key)
        self.url = "https://127.0.0.1:%d/v1/reports" % self.server.port

    def tearDown(self):
        self.server.close()

    def test_another_certificate_gets_no_bytes(self):
        with self.assertRaises(client.PinError):
            client.send(make_code(self.url, "1" * 64), "secret report", timeout=3)
        self.assertTrue(self.server.served.wait(3))
        self.assertEqual(self.server.received, 0)

    def test_the_pinned_certificate_delivers(self):
        result = client.send(make_code(self.url, self.pin), "report", timeout=3)
        self.assertEqual((result.status, result.id), ("delivered", "m-1"))

    def test_a_lost_answer_is_uncertain(self):
        self.server.close()
        self.server = _Server(self.certificate, self.key, answer=False)
        url = "https://127.0.0.1:%d/v1/reports" % self.server.port
        with self.assertRaises(client.UncertainError) as caught:
            client.send(make_code(url, self.pin), "report", timeout=3)
        self.assertIn("may or may not have arrived", str(caught.exception))
        self.assertGreater(self.server.received, 0)

    def test_a_file_is_streamed_with_its_length(self):
        path = os.path.join(self.folder, "notes.txt")
        with open(path, "wb") as file:
            file.write(b"x" * 300000)
        result = client.send_file(make_code(self.url, self.pin), path, caption="Here", timeout=3, answer_timeout=3)
        self.assertEqual((result.status, result.id), ("delivered", "m-1"))
        head, _, body = self.server.requests[0].partition(b"\r\n\r\n")
        lines = head.decode("ascii").split("\r\n")
        headers = {name.strip().lower(): value.strip() for name, _, value in (line.partition(":") for line in lines[1:])}
        self.assertEqual(lines[0], "POST /v1/reports/files HTTP/1.1")
        self.assertEqual(int(headers["content-length"]), len(body))
        self.assertNotIn("transfer-encoding", headers)
        self.assertNotIn("origin", headers)
        self.assertTrue(headers["content-type"].startswith("multipart/form-data; boundary=MessageLink-"))
        self.assertIn(b"filename*=UTF-8''notes.txt\r\nContent-Type: text/plain\r\n\r\n" + b"x" * 300000, body)


if __name__ == "__main__":
    unittest.main(verbosity=2)
