# Copyright (c) 2026 Wrenchware. MIT License; see LICENSE.
"""Client for a Message Link server's report drop box.

Standard library only, Python 3.10 or later. Shared by the ml-report script and the Hermes delivery plugin.

A connection code is ``mlrc1.`` followed by base64url (no padding) of a JSON object::

    {"v": 1, "url": "https://<host>[:port]/v1/reports", "sha256": "<64 lowercase hex>", "token": "mlr1_<43 base64url>"}

``sha256`` is the SHA-256 of the server's DER certificate. The certificate is self-signed, so the client pins it instead
of checking a name: the TLS handshake completes, the pin is compared, and only then is any request byte sent.

A file goes to ``/v1/reports/files`` on the same connection rules, as ``multipart/form-data`` with its length always
given: an optional ``caption`` part (a report's text, with its limits), then one ``file`` part named by
``filename*=UTF-8''...`` (the base name only) with its type guessed from the name. The file is streamed from disk.

A file the owner sent this profile comes from ``GET /v1/reports/files/<id>`` (32 lowercase hex), on the same rules: its
bytes, with ``Content-Length`` and the name in ``Content-Disposition``. It is streamed into a temporary file beside where
it goes and renamed into place only once whole, under its name cleaned again here, never over another file.

Neither the code nor the token ever appears in an error message; a message may name the host, a file's base name, and
the folder a download goes to.
"""

import base64
import binascii
import hashlib
import hmac
import http.client
import json
import mimetypes
import pathlib
import re
import secrets
import socket
import ssl
import sys
import tempfile
import time
import unicodedata
import urllib.parse

__all__ = [
    "ReportError", "SetupError", "CodeError", "PinError", "UnreachableError", "RefusedError", "UncertainError",
    "TooLargeError", "SpaceFullError", "Result", "read_code", "send", "send_file", "check_file", "check",
    "check_file_id", "fetch_file", "exit_code", "MAX_TEXT", "MAX_BODY", "MAX_FILE", "TIMEOUT", "FILE_TIMEOUT",
]

PREFIX = "mlrc1."
PATH = "/v1/reports"
CHECK_PATH = "/v1/reports/check"
FILES_PATH = "/v1/reports/files"
MAX_TEXT = 8000          # characters, after trimming
MAX_BODY = 16 * 1024     # bytes on the wire
MAX_FILE = 100 * 1024 * 1024
TIMEOUT = 10.0           # seconds, for connecting and for each read
FILE_TIMEOUT = 120.0     # seconds, for each write and read once a file's connection is open: the server seals the
                         # whole file before it answers
_CHUNK = 256 * 1024

_BASE64URL = re.compile(r"[A-Za-z0-9_-]+")
_SHA256 = re.compile(r"[0-9a-f]{64}")
_TOKEN = re.compile(r"mlr1_[A-Za-z0-9_-]{43}")
_KEY = re.compile(r"[A-Za-z0-9._-]{1,64}")
_FILE_ID = re.compile(r"[0-9a-f]{32}")

UNKNOWN_CODE = ("the server doesn't know this code (turned off, replaced, "
                "or not from the home network)")


class ReportError(Exception):
    """A report or check that did not succeed. ``exit_code`` is what a command line tool should exit with."""
    exit_code = 1


class SetupError(ReportError):
    """Something to fix in the setup: the code, the pin or the network."""
    exit_code = 2


class CodeError(SetupError):
    """The connection code is missing or malformed. Nothing was sent."""


class PinError(SetupError):
    """The server's certificate is not the one the code names. Nothing was sent."""


class UnreachableError(SetupError):
    """The server could not be reached. Nothing was sent."""


class RefusedError(ReportError):
    """The server answered, but not with success; or the text was refused before connecting."""


class UncertainError(RefusedError):
    """The request was sent but no usable answer came back: the report may have arrived. Never send it again."""


class TooLargeError(RefusedError):
    """The file is over 100 MB: refused before connecting, or by the server. Nothing was stored."""


class SpaceFullError(RefusedError):
    """The server's space for Hermes files is full. Nothing was stored; the owner makes room on the server's page."""


class Result:
    """A successful answer: ``status`` is "delivered", "duplicate" or "ok" (a check); ``id`` the message id if given."""

    def __init__(self, status, id=None):
        self.status = status
        self.id = id

    def __repr__(self):
        return "Result(%r, %r)" % (self.status, self.id)


def exit_code(outcome):
    """0 for a Result (delivered, duplicate, check passed) or None; 1 for a refusal or failure; 2 for a setup problem."""
    if outcome is None or isinstance(outcome, Result):
        return 0
    if isinstance(outcome, ReportError):
        return outcome.exit_code
    return 1


def read_code(code):
    """Validate a connection code. Returns ``(url_parts, sha256_hex, token)``; url_parts is a urllib SplitResult.

    Raises CodeError, with a plain message naming the rule, for anything else.
    """
    if not isinstance(code, str) or not code.strip():
        raise CodeError("there is no connection code")
    code = code.strip()
    if not code.startswith(PREFIX):
        raise CodeError("this isn't a Message Link connection code (wrong prefix)")
    payload = code[len(PREFIX):]
    if "=" in payload:
        raise CodeError("the connection code has padding (=), which it never has")
    if not _BASE64URL.fullmatch(payload) or len(payload) % 4 == 1:
        raise CodeError("the connection code isn't valid base64url")
    try:
        raw = base64.b64decode(payload + "=" * (-len(payload) % 4), altchars=b"-_", validate=True)
        data = json.loads(raw.decode("utf-8"), object_pairs_hook=_unique, parse_constant=_no_constant)
    except (binascii.Error, ValueError):
        raise CodeError("the connection code isn't readable") from None
    if not isinstance(data, dict):
        raise CodeError("the connection code isn't a JSON object")

    version = data.get("v")
    if type(version) is not int or version != 1:
        raise CodeError("the connection code is for another version (v must be 1)")

    url = data.get("url")
    if not isinstance(url, str):
        raise CodeError("the connection code has no address")
    parts = _check_url(url)

    pin = data.get("sha256")
    if not isinstance(pin, str) or not _SHA256.fullmatch(pin):
        raise CodeError("the connection code's certificate fingerprint isn't 64 lowercase hex characters")

    token = data.get("token")
    if not isinstance(token, str) or not _TOKEN.fullmatch(token):
        raise CodeError("the connection code's token isn't in the expected form")
    return parts, pin, token


def _unique(pairs):
    seen = {}
    for key, value in pairs:
        if key in seen:
            raise ValueError("duplicate field")
        seen[key] = value
    return seen


def _no_constant(name):
    raise ValueError("not JSON")


def _check_url(url):
    if any(ord(c) <= 0x20 or ord(c) == 0x7F for c in url) or not url.isascii():
        raise CodeError("the connection code's address has spaces or other characters an address can't have")
    if "?" in url:
        raise CodeError("the connection code's address has a query, which it never has")
    if "#" in url:
        raise CodeError("the connection code's address has a fragment, which it never has")
    try:
        parts = urllib.parse.urlsplit(url)
    except ValueError:
        raise CodeError("the connection code's address isn't a valid address") from None
    if parts.scheme != "https" or not url.startswith("https://"):
        raise CodeError("the connection code's address isn't https")
    if "@" in parts.netloc:
        raise CodeError("the connection code's address has a user name in it, which it never has")
    try:
        host, port = parts.hostname, parts.port
    except ValueError:
        raise CodeError("the connection code's address has an invalid port") from None
    if not host:
        raise CodeError("the connection code's address has no host")
    if port == 0 or parts.netloc.endswith(":"):
        raise CodeError("the connection code's address has an invalid port")
    if parts.path != PATH:
        raise CodeError("the connection code's address doesn't end in /v1/reports")
    return parts


def _validate_text(text, what="report"):
    if not isinstance(text, str):
        raise RefusedError("the %s has no text" % what)
    trimmed = text.strip()
    if not trimmed:
        raise RefusedError("the %s is empty" % what)
    # Counted as the server counts: UTF-16 units, so a character outside the Basic Multilingual Plane counts twice.
    if len(trimmed) + sum(1 for c in trimmed if ord(c) > 0xFFFF) > MAX_TEXT:
        raise RefusedError("the %s is longer than %d characters" % (what, MAX_TEXT))
    try:
        body = text.encode("utf-8")
    except UnicodeEncodeError:
        raise RefusedError("the %s isn't valid UTF-8 text" % what) from None
    if len(body) > MAX_BODY:
        raise RefusedError("the %s is larger than %d KiB" % (what, MAX_BODY // 1024))
    return body


def _validate_key(key):
    if key is not None and (not isinstance(key, str) or not _KEY.fullmatch(key)):
        raise CodeError("the key must be 1 to 64 of A-Z, a-z, 0-9, dot, underscore or hyphen")


def _base_name(path):
    """The last part of a path, by either separator, so no folder is ever sent or shown."""
    return re.split(r"[\\/]", str(path))[-1]


def _open_file(path):
    """Open a file to send and measure it. Returns (open binary file, size, base name); refuses an empty, missing,
    unreadable or over-size file. The caller closes the file."""
    if not isinstance(path, str) or not path.strip():
        raise RefusedError("there's no file to send")
    name = _base_name(path)
    try:
        file = open(path, "rb")
    except FileNotFoundError:
        raise RefusedError("there's no file named %s" % name) from None
    except OSError as error:
        raise RefusedError("can't read the file %s (%s)" % (name, _reason(error))) from None
    try:
        size = file.seek(0, 2)
        file.seek(0)
    except OSError as error:
        file.close()
        raise RefusedError("can't read the file %s (%s)" % (name, _reason(error))) from None
    if size == 0:
        file.close()
        raise RefusedError("the file %s is empty" % name)
    if size > MAX_FILE:
        file.close()
        raise TooLargeError("the file %s is larger than %d MB, the most a file can be" % (name, MAX_FILE // (1024 * 1024)))
    return file, size, name


def check_file(path):
    """Refuse, as send_file would before connecting, a file that can't be sent. Returns its size in bytes."""
    file, size, _ = _open_file(path)
    file.close()
    return size


def _content_type(name):
    kind, encoding = mimetypes.guess_type(name, strict=False)
    if encoding is not None:
        # A compressed file is sent as what it is on disk, not as what it holds.
        return {"gzip": "application/gzip", "bzip2": "application/x-bzip2", "xz": "application/x-xz"}.get(
            encoding, "application/octet-stream")
    return kind or "application/octet-stream"


class _PinnedConnection(http.client.HTTPSConnection):
    """HTTPS that trusts exactly one certificate, compared before any request byte is written."""

    def __init__(self, host, port, pin, timeout):
        context = ssl.create_default_context()
        context.check_hostname = False
        context.verify_mode = ssl.CERT_NONE
        super().__init__(host, port, timeout=timeout, context=context)
        self._pin_context = context
        self._pin = pin

    def connect(self):
        where = _where(self.host, self.port)
        try:
            raw = socket.create_connection((self.host, self.port), self.timeout, self.source_address)
        except OSError as error:
            raise UnreachableError("can't reach the server at %s (%s)" % (where, _reason(error))) from None
        try:
            tls = self._pin_context.wrap_socket(raw, server_hostname=self.host)
        except (OSError, ssl.SSLError) as error:
            raw.close()
            raise UnreachableError("can't open a secure connection to %s (%s)" % (where, _reason(error))) from None
        der = tls.getpeercert(binary_form=True)
        if not der or not hmac.compare_digest(hashlib.sha256(der).hexdigest(), self._pin):
            tls.close()
            raise PinError("the server at %s isn't the one this code was made for (its certificate doesn't match)" % where)
        self.sock = tls


def _where(host, port):
    return ("[%s]:%d" if ":" in host else "%s:%d") % (host, port)


def _reason(error):
    if isinstance(error, socket.timeout):
        return "timed out"
    if isinstance(error, ConnectionRefusedError):
        return "connection refused"
    if isinstance(error, socket.gaierror):
        return "unknown host"
    if isinstance(error, ssl.SSLError):
        return "TLS failed"
    return error.strerror or type(error).__name__


def _exchange(parts, pin, token, method, path, body=None, headers=None, timeout=TIMEOUT, what="report",
              answer_timeout=None, deadline=None, receive=None):
    """One request on a fresh pinned connection. Returns (status, headers, body bytes). Never follows redirects.

    ``timeout`` bounds connecting; ``answer_timeout``, when given, each write and read after that; ``deadline`` (a
    time.monotonic() value), when given, the wait for the answer once the request is sent. ``receive``, when given,
    takes the response while the connection is open and returns what stands for its body; it reports its own failures."""
    connection = _PinnedConnection(parts.hostname, parts.port or 443, pin, timeout)
    all_headers = {"Host": parts.netloc, "Authorization": "Bearer " + token, "Connection": "close"}
    all_headers.update(headers or {})
    try:
        connection.connect()
        if answer_timeout is not None:
            connection.sock.settimeout(answer_timeout)
        if isinstance(body, _Body):
            body.sock = connection.sock
        try:
            try:
                connection.request(method, path, body=body, headers=all_headers)
            except OSError:
                # The server may have answered before taking the whole body (a refusal) and closed: read that answer
                # if it is there. A body cut short (a write that failed or ran past its deadline) never reached the
                # server whole, so the server kept nothing of it.
                if not isinstance(body, _Body):
                    raise
                if not body.finished:
                    try:
                        response = connection.getresponse()
                        return response.status, response, response.read(64 * 1024)
                    except (OSError, http.client.HTTPException):
                        raise RefusedError("the connection failed while the %s was being sent, so it wasn't delivered"
                                           % what) from None
            if deadline is not None:
                connection.sock.settimeout(max(1.0, min(answer_timeout or FILE_TIMEOUT, deadline - time.monotonic())))
            response = connection.getresponse()
            answer = receive(response) if receive is not None else response.read(64 * 1024)
            return response.status, response, answer
        except (OSError, http.client.HTTPException) as error:
            if method == "GET":
                # A GET changes nothing on the server, so a lost answer is only a failure.
                raise RefusedError("no answer from %s (%s)" % (_where(parts.hostname, parts.port or 443), _reason(error)
                                   if isinstance(error, OSError) else "the answer was unreadable")) from None
            # The request may have reached the server: say so, and never retry it.
            raise UncertainError("no answer from %s (%s); the %s may or may not have arrived"
                               % (_where(parts.hostname, parts.port or 443), _reason(error) if isinstance(error, OSError)
                                  else "the answer was unreadable", what)) from None
    finally:
        connection.close()


def _error_word(answer):
    try:
        data = json.loads(answer.decode("utf-8"))
    except (UnicodeDecodeError, ValueError):
        return None
    return data.get("error") if isinstance(data, dict) and isinstance(data.get("error"), str) else None


SPACE_FULL = ("Message Link's space for Hermes files is full (space_full); the owner can delete files on the server's "
              "page to make room")


def _failure(status, response, answer, report=True, what="report"):
    if 300 <= status < 400:
        return RefusedError("the server answered with a redirect (%d), which is never followed" % status)
    if status == 404:
        return RefusedError(UNKNOWN_CODE)
    if status == 409:
        return RefusedError("this key was already used for a different %s (key_reused)" % what)
    if status == 400:
        word = _error_word(answer)
        reason = {"empty": "the report is empty", "invalid_text": "the %s's text isn't valid" % what,
                  "invalid_key": "the key isn't valid", "empty_file": "the file is empty",
                  "invalid_file": "the server couldn't use the file"}.get(word, "the server couldn't use the %s" % what)
        return RefusedError("%s (%s)" % (reason, word or "bad request"))
    if status == 411:
        return RefusedError("the server needs the %s's length" % what)
    if status == 413:
        if what == "file":
            return TooLargeError("the file is larger than the server takes (file_too_large)")
        return RefusedError("the report is too large")
    if status == 415:
        return RefusedError("the server refused the %s's content type" % what)
    if status == 429:
        after = (response.getheader("Retry-After") or "").strip()
        wait = ("; try again in %s seconds" % after) if after.isdigit() else ""
        return RefusedError("too many reports for now (rate_limited)%s" % wait)
    if status == 503:
        return RefusedError("the server isn't ready (starting, stopping, or Hermes isn't loaded)")
    if status == 507 and what == "file":
        return SpaceFullError(SPACE_FULL)
    if not report:
        return RefusedError("the server answered %d" % status)
    # Every answer above says nothing was stored; an unexpected one doesn't say, so it counts as uncertain.
    return UncertainError("the server answered %d; the %s may or may not have arrived" % (status, what))


def _result(status, answer):
    try:
        data = json.loads(answer.decode("utf-8"))
    except (UnicodeDecodeError, ValueError):
        data = None
    message_id = data.get("id") if isinstance(data, dict) and isinstance(data.get("id"), str) else None
    return Result("delivered" if status == 202 else "duplicate", message_id)


def send(code, text, key=None, timeout=TIMEOUT):
    """Post one report. Returns Result("delivered" or "duplicate", id); raises ReportError otherwise."""
    parts, pin, token = read_code(code)
    _validate_key(key)
    body = _validate_text(text)
    headers = {"Content-Type": "text/plain; charset=utf-8"}
    if key is not None:
        headers["Idempotency-Key"] = key
    status, response, answer = _exchange(parts, pin, token, "POST", PATH, body, headers, timeout)
    if status in (200, 202):
        return _result(status, answer)
    raise _failure(status, response, answer)


def _multipart(boundary, caption, name, content_type):
    """The bytes before and after the file's own: the caption part, if any, and the file part's head; then its end."""
    head = b""
    if caption is not None:
        head += (b"--" + boundary + b"\r\nContent-Disposition: form-data; name=\"caption\"\r\n"
                 b"Content-Type: text/plain; charset=utf-8\r\n\r\n" + caption + b"\r\n")
    head += (b"--" + boundary + b"\r\nContent-Disposition: form-data; name=\"file\"; filename*=UTF-8''"
             + urllib.parse.quote(name, safe="").encode("ascii") + b"\r\nContent-Type: "
             + content_type.encode("ascii") + b"\r\n\r\n")
    return head, b"\r\n--" + boundary + b"--\r\n"


class _Body:
    """A file's body, read from disk a piece at a time. A file that shrinks while it is read, or one still being sent at
    ``deadline`` (a time.monotonic() value), stops the request short, which the server never stores: so a caller that
    gives up waiting never has the file arrive after all. Each write is given only the time left (``sock``, set once
    connected), so one that blocks can't carry the end of the body past the deadline. ``finished`` once the last byte
    has been handed over."""

    def __init__(self, head, file, size, tail, deadline=None):
        self.head, self.file, self.size, self.tail, self.deadline = head, file, size, tail, deadline
        self.sock = None
        self.finished = False

    def __iter__(self):
        self._pace()
        yield self.head
        left = self.size
        while left > 0:
            self._pace()
            piece = self.file.read(min(_CHUNK, left))
            if not piece:
                raise RefusedError("the file changed while it was being sent, and wasn't delivered")
            left -= len(piece)
            yield piece
        self._pace()
        yield self.tail
        self.finished = True

    def _pace(self):
        if self.deadline is None:
            return
        left = self.deadline - time.monotonic()
        if left <= 0:
            raise RefusedError("the file took too long to send, and wasn't delivered")
        if self.sock is not None:
            self.sock.settimeout(left)


def _stream(head, file, size, tail, deadline=None):
    """The body of one file (see _Body)."""
    return _Body(head, file, size, tail, deadline)


def send_file(code, path, caption=None, key=None, name=None, timeout=TIMEOUT, answer_timeout=FILE_TIMEOUT, deadline=None):
    """Post one file, with an optional caption; ``name`` names it instead of the path's own base name. ``deadline`` (a
    time.monotonic() value) ends the upload as not delivered if it is still sending then, and the wait for its answer
    as uncertain. Returns
    Result("delivered" or "duplicate", id); raises ReportError (TooLargeError, SpaceFullError among them) otherwise.

    An empty, missing, unreadable or over-size file, a caption over a report's limits and a bad key are refused before
    connecting."""
    parts, pin, token = read_code(code)
    _validate_key(key)
    body = None
    if caption is not None and caption.strip():
        body = _validate_text(caption, "caption")
    file, size, own_name = _open_file(path)
    try:
        name = (_base_name(name).strip() if isinstance(name, str) else "") or own_name
        boundary = ("MessageLink-" + secrets.token_hex(16)).encode("ascii")
        head, tail = _multipart(boundary, body, name, _content_type(name))
        headers = {"Content-Type": "multipart/form-data; boundary=" + boundary.decode("ascii"),
                   "Content-Length": str(len(head) + size + len(tail))}
        if key is not None:
            headers["Idempotency-Key"] = key
        status, response, answer = _exchange(parts, pin, token, "POST", FILES_PATH, _stream(head, file, size, tail, deadline),
                                             headers, timeout, "file", answer_timeout, deadline)
    finally:
        file.close()
    if status in (200, 202):
        return _result(status, answer)
    raise _failure(status, response, answer, what="file")


def check(code, timeout=TIMEOUT):
    """Test a code against its server. Returns Result("ok"); raises ReportError otherwise."""
    parts, pin, token = read_code(code)
    status, response, answer = _exchange(parts, pin, token, "GET", CHECK_PATH, None, None, timeout)
    if status == 204:
        return Result("ok")
    raise _failure(status, response, answer, report=False)


def check_file_id(file_id):
    """Refuse, as fetch_file would before connecting, anything but a file id: 32 lowercase hex characters."""
    if not isinstance(file_id, str) or not _FILE_ID.fullmatch(file_id):
        raise SetupError("a file id is 32 lowercase hex characters (0-9, a-f)")


def fetch_file(code, file_id, folder, timeout=TIMEOUT, answer_timeout=FILE_TIMEOUT):
    """Download a file the owner sent this profile into ``folder`` (made if missing). Returns the path it was saved at.

    A bad id is refused before connecting (SetupError). The file goes into a temporary file in ``folder`` first and is
    renamed into place only once whole, its length the one the server gave; anything short of that leaves nothing. Its
    name is the server's, cleaned again here, with " (2)", " (3)" ... before the extension when it is taken."""
    check_file_id(file_id)
    parts, pin, token = read_code(code)
    folder = pathlib.Path(folder).absolute()
    try:
        folder.mkdir(parents=True, exist_ok=True)
        file = tempfile.NamedTemporaryFile("wb", prefix=".ml-report-", suffix=".part", dir=folder, delete=False)
    except OSError as error:
        raise RefusedError("can't save into %s (%s)" % (folder, _reason(error))) from None
    temporary = pathlib.Path(file.name)
    saved = None
    try:
        with file:
            status, response, answer = _exchange(parts, pin, token, "GET", FILES_PATH + "/" + file_id, None, None,
                                                 timeout, "file", answer_timeout, receive=lambda r: _receive(r, file))
        if status != 200:
            raise _fetch_failure(status, response, answer)
        saved = _place(temporary, folder, answer)
        return str(saved)
    finally:
        if saved is None:
            try:
                temporary.unlink(missing_ok=True)
            except OSError:
                pass


def _fetch_failure(status, response, answer):
    if status == 404:
        return RefusedError("that file isn't there for this profile (deleted on the server's page, not one the owner sent "
                            "it, or this code was turned off or replaced; ml-report check tells which)")
    if status == 503:
        # A GET changes nothing, so it is safe to run again: the server may be sending another file, starting or stopping.
        return RefusedError("the server couldn't send it just now (busy with another file, starting or stopping); run the "
                            "command again in a moment")
    if 300 <= status < 400:
        return _failure(status, response, answer, report=False)
    return RefusedError("the server answered %d" % status)


def _receive(response, file):
    """A download's body, written to ``file`` a piece at a time. Returns the file's cleaned name; for any answer but 200,
    the answer's first bytes instead."""
    if response.status != 200:
        return response.read(64 * 1024)
    declared = (response.getheader("Content-Length") or "").strip()
    if response.chunked or not (declared.isascii() and declared.isdigit()):
        raise RefusedError("the server didn't say how large the file is, so it wasn't saved")
    length = int(declared)
    if length > MAX_FILE:
        raise RefusedError("the server offered a file larger than %d MB, so it wasn't saved" % (MAX_FILE // (1024 * 1024)))
    name = _clean_name(_disposition_name(response.getheader("Content-Disposition")))
    got = 0
    while got < length:
        try:
            piece = response.read(min(_CHUNK, length - got))
        except (OSError, http.client.HTTPException) as error:
            raise RefusedError("the download of %s broke off (%s), so nothing was saved" % (
                name, _reason(error) if isinstance(error, OSError) else "the connection closed")) from None
        if not piece:
            break
        try:
            file.write(piece)
        except OSError as error:
            raise RefusedError("can't save %s (%s)" % (name, _reason(error))) from None
        got += len(piece)
    if got != length:
        raise RefusedError("the download of %s ended after %d of %d bytes, so nothing was saved" % (name, got, length))
    return name


def _disposition_name(value):
    """The name in a Content-Disposition header: filename*=UTF-8''... first, else filename=; "" for none."""
    if not value:
        return ""
    match = re.search(r"(?:^|;)\s*filename\*\s*=\s*([^;]*)", value, re.IGNORECASE)
    if match:
        charset, _, rest = match.group(1).strip().partition("'")
        encoded = rest.partition("'")[2]
        if charset.lower() == "utf-8":
            try:
                return urllib.parse.unquote(encoded, encoding="utf-8", errors="strict")
            except UnicodeDecodeError:
                pass
    match = re.search(r'(?:^|;)\s*filename\s*=\s*(?:"((?:[^"\\]|\\.)*)"|([^;\s]*))', value, re.IGNORECASE)
    if not match:
        return ""
    return re.sub(r"\\(.)", r"\1", match.group(1)) if match.group(1) is not None else match.group(2)


# Characters that change the order a name is shown in, so one can pass for another extension.
_BIDI = frozenset("\u061c\u200e\u200f\u202a\u202b\u202c\u202d\u202e\u2066\u2067\u2068\u2069")
_WINDOWS_DEVICE = re.compile(r"(con|prn|aux|nul|conin\$|conout\$|com[0-9\u00b9\u00b2\u00b3]|lpt[0-9\u00b9\u00b2\u00b3])(?:[ .].*)?", re.IGNORECASE)
_NAME_BYTES = 200  # leaves room for " (n)" under the 255-byte limit most file systems have


def _clean_name(name):
    """A name safe to save under in a folder: its base name, with no control, line-breaking or bidirectional
    characters, not "." or "..", at most _NAME_BYTES of UTF-8 (the extension kept); "file" when nothing is left."""
    name = "".join(c for c in name or "" if unicodedata.category(c) not in ("Cc", "Zl", "Zp") and c not in _BIDI)
    name = _base_name(name).strip()
    if sys.platform == "win32":
        # Windows: ":" would write a hidden stream of another file, and a device name or a trailing dot isn't a file.
        name = re.sub(r'[<>:"|?*]', "_", name).rstrip(". ")
        if _WINDOWS_DEVICE.fullmatch(name):
            name = "_" + name
    if name in ("", ".", ".."):
        return "file"
    if len(name.encode("utf-8")) <= _NAME_BYTES:
        return name
    stem, extension = _split(name)
    if len(extension.encode("utf-8")) > 32:
        stem, extension = name, ""
    while len((stem + extension).encode("utf-8")) > _NAME_BYTES:
        stem = stem[:-1]
    return (stem.rstrip() or "file") + extension


def _split(name):
    """A name's stem and extension ("a.tar.gz": "a.tar", ".gz"; ".profile": ".profile", "")."""
    dot = name.rfind(".")
    if dot <= 0 or dot == len(name) - 1 or not name[:dot].strip("."):
        return name, ""
    return name[:dot], name[dot:]


def _free_names(name):
    """``name``, then "name (2).ext", "name (3).ext" ..."""
    yield name
    stem, extension = _split(name)
    for number in range(2, 10000):
        yield "%s (%d)%s" % (stem, number, extension)


def _place(temporary, folder, name):
    """Give a whole download the first free name in ``folder``, never over another file. Returns its path.

    Where the file system has hard links, a link to a free name is made or refused in one step, so nothing written
    there meanwhile is ever replaced. Elsewhere the name is claimed first and the download takes its place."""
    links = True
    for candidate in _free_names(name):
        path = folder / candidate
        if links:
            try:
                path.hardlink_to(temporary)
            except FileExistsError:
                continue
            except OSError:
                links = False  # no hard links here (FAT, some mounts): claim the name instead, below
            else:
                try:
                    temporary.unlink()
                except OSError:
                    pass
                return path
        try:
            # Claimed first, so a file that appears meanwhile is never replaced; then the download takes its place.
            path.open("xb").close()
        except FileExistsError:
            continue
        except OSError as error:
            if path.is_symlink() or path.exists():
                continue
            raise RefusedError("can't save %s (%s)" % (candidate, _reason(error))) from None
        try:
            temporary.replace(path)
        except OSError as error:
            try:
                path.unlink(missing_ok=True)
            except OSError:
                pass
            raise RefusedError("can't save %s (%s)" % (candidate, _reason(error))) from None
        return path
    raise RefusedError("there are too many files named %s already" % name)
