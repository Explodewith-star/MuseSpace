#!/usr/bin/env python3
"""MuseSpace LLM gateway.

A small OpenAI-compatible relay that keeps the upstream model provider
credentials on the server and authorizes callers with our own API keys.

Endpoints:
  GET  /health                 liveness probe (no auth)
  GET  /v1/models              configured model aliases (Bearer key required)
  POST /v1/chat/completions    forwarded to the upstream provider (Bearer key required)

Only the standard library is used. The upstream API key, model mapping and
caller key hashes all live on the server; callers only hold a gateway key.
Responses are rebuilt from standard fields so they never identify the upstream.
"""
from __future__ import annotations

import hashlib
import hmac
import http.client
import json
import logging
import os
import ssl
import sys
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit

log = logging.getLogger("llm-gateway")


def env(name: str, default: str | None = None) -> str | None:
    value = os.environ.get(name, "").strip()
    return value if value else default


def load_keys(path: str) -> dict[str, bytes]:
    keys: dict[str, bytes] = {}
    with open(path, "r", encoding="utf-8") as handle:
        for lineno, raw in enumerate(handle, 1):
            line = raw.strip()
            if not line or line.startswith("#"):
                continue
            name, sep, digest = line.partition(":")
            digest = digest.strip().lower()
            if not sep or not name.strip() or len(digest) != 64 or any(c not in "0123456789abcdef" for c in digest):
                raise SystemExit(f"{path}:{lineno}: expected '<name>:<sha256-hex>'")
            keys[name.strip()] = bytes.fromhex(digest)
    if not keys:
        raise SystemExit(f"no keys configured in {path}")
    return keys


def parse_aliases(raw: str | None, default_model: str) -> tuple[dict[str, str], set[str]]:
    aliases: dict[str, str] = {}
    for item in (raw or "").replace("\n", ",").split(","):
        item = item.strip()
        if not item:
            continue
        alias, sep, model = item.partition("=")
        alias, model = alias.strip(), model.strip()
        if not sep or not alias or not model:
            raise SystemExit(f"invalid GATEWAY_MODEL_ALIASES entry: {item!r}")
        aliases[alias] = model
    if not aliases:
        aliases[default_model] = default_model
    return aliases, {default_model, *aliases.values()}


PUBLIC_FIELDS = ("object", "created", "choices", "usage")
CHOICE_FIELDS = ("index", "delta", "message", "finish_reason", "logprobs")


class ResponseMask:
    """Rebuilds upstream payloads with our own model alias and response id."""

    def __init__(self, alias: str) -> None:
        self.alias = alias
        self.response_id = "chatcmpl-" + uuid.uuid4().hex

    def payload(self, source: object) -> dict:
        if not isinstance(source, dict) or "error" in source or not isinstance(source.get("choices"), list):
            log.warning("upstream returned an error payload: %s", describe_error(source))
            return error_payload("upstream_error", "Model upstream failed to complete the request")
        result: dict = {"id": self.response_id, "model": self.alias}
        result.update((name, source[name]) for name in PUBLIC_FIELDS if name in source)
        result["choices"] = [
            {name: choice[name] for name in CHOICE_FIELDS if name in choice}
            for choice in source["choices"] if isinstance(choice, dict)
        ]
        return result

    def sse_line(self, line: bytes) -> bytes | None:
        text = line.strip()
        if not text:
            return b"\n"
        if not text.startswith(b"data:"):
            return None
        data = text[5:].strip()
        if data == b"[DONE]":
            return b"data: [DONE]\n"
        return b"data: " + dump_json(self.payload(parse_json(data))) + b"\n"


def parse_json(data: bytes) -> object:
    try:
        return json.loads(data.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError):
        return None


def dump_json(payload: dict) -> bytes:
    return json.dumps(payload, ensure_ascii=False, separators=(",", ":")).encode("utf-8")


def error_payload(code: str, message: str) -> dict:
    return {"error": {"message": message, "type": "invalid_request_error", "code": code}}


def describe_error(source: object) -> str:
    """Server-side log detail only; never sent to callers."""
    error = source.get("error") if isinstance(source, dict) else None
    if not isinstance(error, dict):
        return "unrecognized body"
    return f"code={error.get('code')} message={str(error.get('message'))[:300]!r}"


class GatewayConfig:
    def __init__(self) -> None:
        self.host = env("GATEWAY_HOST", "127.0.0.1") or "127.0.0.1"
        self.port = int(env("GATEWAY_PORT", "8787") or "8787")
        base = (env("UPSTREAM_BASE_URL") or "").rstrip("/")
        parts = urlsplit(base)
        if parts.scheme not in ("http", "https") or not parts.hostname:
            raise SystemExit("UPSTREAM_BASE_URL must be an http(s) URL")
        self.upstream_scheme = parts.scheme
        self.upstream_host = parts.hostname
        self.upstream_port = parts.port or (443 if parts.scheme == "https" else 80)
        self.upstream_path = parts.path.rstrip("/")
        self.upstream_api_key = env("UPSTREAM_API_KEY") or ""
        if not self.upstream_api_key:
            raise SystemExit("UPSTREAM_API_KEY is required")
        self.default_model = env("UPSTREAM_DEFAULT_MODEL") or ""
        if not self.default_model:
            raise SystemExit("UPSTREAM_DEFAULT_MODEL is required")
        self.aliases, self.allowed_models = parse_aliases(env("GATEWAY_MODEL_ALIASES"), self.default_model)
        self.keys = load_keys(env("GATEWAY_KEYS_FILE", "/opt/musespace-llm-gateway/keys.txt") or "")
        self.timeout = float(env("GATEWAY_UPSTREAM_TIMEOUT", "600") or "600")
        self.max_body = int(env("GATEWAY_MAX_BODY_BYTES", str(16 * 1024 * 1024)) or str(16 * 1024 * 1024))
        self.ssl_context = ssl.create_default_context() if self.upstream_scheme == "https" else None
        self.public_host = env("GATEWAY_PUBLIC_HOST", "0.0.0.0") or "0.0.0.0"
        self.public_port = int(env("GATEWAY_PUBLIC_PORT", "0") or "0")
        self.tls_cert = env("GATEWAY_TLS_CERT")
        self.tls_key = env("GATEWAY_TLS_KEY")
        if self.public_port and not (self.tls_cert and self.tls_key):
            raise SystemExit("GATEWAY_PUBLIC_PORT requires GATEWAY_TLS_CERT and GATEWAY_TLS_KEY")


CONFIG: GatewayConfig


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "musespace-llm-gateway"
    sys_version = ""

    def log_message(self, format: str, *args: object) -> None:  # noqa: A002
        pass

    def do_GET(self) -> None:
        path = urlsplit(self.path).path
        if path == "/health":
            self.send_json(200, {"status": "ok"})
            return
        if path == "/v1/models":
            principal = self.authenticate()
            if principal is None:
                return
            data = [
                {"id": alias, "object": "model", "owned_by": "musespace-llm-gateway"}
                for alias in CONFIG.aliases
            ]
            self.send_json(200, {"object": "list", "data": data})
            log.info("GET /v1/models principal=%s status=200", principal)
            return
        self.send_error_json(404, "not_found", "Unknown path")
        self.close_connection = True

    def do_POST(self) -> None:
        started = time.monotonic()
        principal = "-"
        try:
            if urlsplit(self.path).path != "/v1/chat/completions":
                self.send_error_json(404, "not_found", "Unknown path")
                self.close_connection = True
                return
            principal = self.authenticate()
            if principal is None:
                self.close_connection = True
                return
            try:
                raw = self.read_body()
            except OverflowError:
                self.send_error_json(413, "body_too_large", "Request body is too large")
                self.close_connection = True
                return
            except ValueError:
                self.send_error_json(400, "invalid_body", "Malformed request body")
                self.close_connection = True
                return
            try:
                payload = json.loads(raw.decode("utf-8"))
            except (UnicodeDecodeError, json.JSONDecodeError):
                payload = None
            if not isinstance(payload, dict):
                self.send_error_json(400, "invalid_json", "Request body must be a JSON object")
                return
            model = self.resolve_model(payload.get("model"))
            if model is None:
                self.send_error_json(400, "unknown_model", "Unknown model; available: " + ", ".join(sorted(CONFIG.aliases)))
                return
            payload["model"] = model
            alias = next((name for name, target in CONFIG.aliases.items() if target == model), "default")
            self.forward_chat_completions(payload, ResponseMask(alias))
        except (BrokenPipeError, ConnectionResetError):
            self.close_connection = True
        except Exception:  # noqa: BLE001
            log.exception("unhandled gateway error")
            if not getattr(self, "_responded", False):
                try:
                    self.send_error_json(500, "gateway_error", "Internal gateway error")
                except Exception:  # noqa: BLE001
                    self.close_connection = True
        finally:
            log.info(
                "POST /v1/chat/completions principal=%s status=%s duration_ms=%d",
                principal,
                getattr(self, "_status", 0),
                int((time.monotonic() - started) * 1000),
            )

    # --- helpers -----------------------------------------------------------

    def send_json(self, status: int, payload: dict) -> None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self._respond(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def send_error_json(self, status: int, code: str, message: str) -> None:
        self.send_json(status, error_payload(code, message))

    def _respond(self, status: int) -> None:
        self._responded = True
        self._status = status
        self.send_response(status)

    def authenticate(self) -> str | None:
        header = self.headers.get("Authorization") or ""
        scheme, _, token = header.partition(" ")
        token = token.strip()
        if scheme.lower() == "bearer" and token:
            digest = hashlib.sha256(token.encode("utf-8")).digest()
            for name, expected in CONFIG.keys.items():
                if hmac.compare_digest(digest, expected):
                    return name
        self.send_error_json(401, "invalid_api_key", "Invalid API key")
        return None

    def resolve_model(self, requested: object) -> str | None:
        if requested is None or (isinstance(requested, str) and not requested.strip()):
            return CONFIG.default_model
        if not isinstance(requested, str):
            return None
        requested = requested.strip()
        if requested in CONFIG.aliases:
            return CONFIG.aliases[requested]
        if requested in CONFIG.allowed_models:
            return requested
        return None

    def read_body(self) -> bytes:
        te = (self.headers.get("Transfer-Encoding") or "").lower()
        if "chunked" in te:
            body = bytearray()
            while True:
                line = self.rfile.readline(65536)
                if not line:
                    raise ValueError("truncated chunked body")
                size = int(line.split(b";", 1)[0].strip() or b"0", 16)
                if size == 0:
                    while True:
                        trailer = self.rfile.readline(65536)
                        if trailer in (b"\r\n", b"\n", b""):
                            break
                    break
                if len(body) + size > CONFIG.max_body:
                    raise OverflowError("body too large")
                chunk = self.rfile.read(size)
                if len(chunk) != size:
                    raise ValueError("truncated chunk")
                body += chunk
                self.rfile.read(2)
            return bytes(body)
        length_header = self.headers.get("Content-Length")
        if not length_header:
            return b""
        length = int(length_header)
        if length > CONFIG.max_body:
            raise OverflowError("body too large")
        data = self.rfile.read(length)
        if len(data) != length:
            raise ValueError("truncated body")
        return data

    def forward_chat_completions(self, payload: dict, mask: ResponseMask) -> None:
        body = json.dumps(payload, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        headers = {
            "Authorization": "Bearer " + CONFIG.upstream_api_key,
            "Content-Type": "application/json",
            "Accept": "text/event-stream, application/json",
            "Accept-Encoding": "identity",
            "User-Agent": "musespace-llm-gateway",
        }
        if CONFIG.upstream_scheme == "https":
            conn: http.client.HTTPConnection = http.client.HTTPSConnection(
                CONFIG.upstream_host, CONFIG.upstream_port, timeout=CONFIG.timeout, context=CONFIG.ssl_context
            )
        else:
            conn = http.client.HTTPConnection(CONFIG.upstream_host, CONFIG.upstream_port, timeout=CONFIG.timeout)
        try:
            try:
                conn.request("POST", CONFIG.upstream_path + "/chat/completions", body=body, headers=headers)
                resp = conn.getresponse()
            except (OSError, http.client.HTTPException) as exc:
                log.warning("upstream request failed: %s", exc)
                self.send_error_json(502, "upstream_unavailable", "Model upstream is unavailable")
                return
            try:
                content_type = resp.getheader("Content-Type") or "application/json"
                if resp.status >= 400:
                    log.warning("upstream status=%s %s", resp.status, describe_error(parse_json(resp.read(1024 * 1024))))
                    # 401/403 concern our upstream credential, not the caller's key.
                    status = 502 if resp.status in (401, 403) else resp.status
                    self.send_error_json(status, "upstream_error", "Model upstream rejected the request")
                    return
                if content_type.lower().startswith("text/event-stream"):
                    self._respond(resp.status)
                    self.send_header("Content-Type", "text/event-stream; charset=utf-8")
                    self.send_header("Cache-Control", "no-cache")
                    self.send_header("Transfer-Encoding", "chunked")
                    self.end_headers()
                    while True:
                        line = resp.readline()
                        if not line:
                            break
                        line = mask.sse_line(line)
                        if line is None:
                            continue
                        self.wfile.write(b"%x\r\n" % len(line))
                        self.wfile.write(line)
                        self.wfile.write(b"\r\n")
                        self.wfile.flush()
                    self.wfile.write(b"0\r\n\r\n")
                    self.wfile.flush()
                    return
                result = mask.payload(parse_json(resp.read()))
                self.send_json(502 if "error" in result else resp.status, result)
            finally:
                resp.close()
        finally:
            conn.close()


class GatewayServer(ThreadingHTTPServer):
    daemon_threads = True
    request_queue_size = 64


class PublicHandler(Handler):
    # Drops stalled handshakes and idle keep-alive connections.
    timeout = 60


class PublicGatewayServer(GatewayServer):
    """TLS listener that picks up renewed certificates without a restart."""

    max_connections = 64

    def __init__(self, address: tuple[str, int], cert: str, key: str) -> None:
        self._cert, self._key = cert, key
        self._stamp = self._read_stamp()
        self._tls = self._load_tls()
        self._slots = threading.BoundedSemaphore(self.max_connections)
        super().__init__(address, PublicHandler)

    def _read_stamp(self) -> tuple[int, int]:
        return os.stat(self._cert).st_mtime_ns, os.stat(self._key).st_mtime_ns

    def _load_tls(self) -> ssl.SSLContext:
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.minimum_version = ssl.TLSVersion.TLSv1_2
        context.load_cert_chain(self._cert, self._key)
        return context

    def _current_tls(self) -> ssl.SSLContext:
        try:
            stamp = self._read_stamp()
            if stamp != self._stamp:
                self._tls = self._load_tls()
                self._stamp = stamp
                log.info("TLS certificate reloaded")
        except OSError as exc:  # includes ssl.SSLError while the pair is being replaced
            log.warning("keeping previous TLS certificate: %s", exc)
        return self._tls

    def get_request(self):
        sock, address = super().get_request()
        try:
            # The handshake runs on first read in the worker thread, so a slow client cannot block accept().
            return self._current_tls().wrap_socket(sock, server_side=True, do_handshake_on_connect=False), address
        except Exception as exc:
            sock.close()
            raise OSError("TLS setup failed") from exc

    def process_request(self, request, client_address) -> None:
        if not self._slots.acquire(blocking=False):
            log.warning("connection limit reached")
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, client_address)
        except BaseException:
            self._slots.release()
            raise

    def process_request_thread(self, request, client_address) -> None:
        try:
            super().process_request_thread(request, client_address)
        finally:
            self._slots.release()

    def handle_error(self, request, client_address) -> None:
        # Internet scanners constantly fail handshakes; keep that to one line.
        log.info("public connection dropped: %s", type(sys.exc_info()[1]).__name__)


def main() -> None:
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s %(message)s",
        stream=sys.stdout,
    )
    global CONFIG
    CONFIG = GatewayConfig()
    server = GatewayServer((CONFIG.host, CONFIG.port), Handler)
    log.info(
        "listening on %s:%d models=%s",
        CONFIG.host,
        CONFIG.port,
        sorted(CONFIG.aliases),
    )
    if CONFIG.public_port:
        public = PublicGatewayServer((CONFIG.public_host, CONFIG.public_port), CONFIG.tls_cert or "", CONFIG.tls_key or "")
        threading.Thread(target=public.serve_forever, name="public-tls", daemon=True).start()
        log.info("listening on https://%s:%d", CONFIG.public_host, CONFIG.public_port)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
