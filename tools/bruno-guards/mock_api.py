# Faux serveur Atlas pour tester les gardes de la collection Bruno SANS l'API ni l'INPI.
#
# Aucun appel sortant : il journalise chaque requête reçue et son statut (identifiants masqués) et
# répond de façon minimale mais cohérente (comptes, jetons, cookie de refresh, session INPI
# simulée). Le scénario (statut du Connect, des appels PI, du refresh, du défi 2FA, révocation au
# logout) vient d'un fichier JSON. Utilisé par tools/bruno-guards/check.sh.
#
# Usage : python3 -I mock_api.py <port> <journal.jsonl> <scenario.json>
import json
import secrets
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

port, log_path, config_path = int(sys.argv[1]), sys.argv[2], sys.argv[3]
with open(config_path, encoding="utf-8") as f:
    CFG = json.load(f)

lock = threading.Lock()
users = {}       # email -> {"twofa", "deleted", "connected"}
tokens = {}      # jeton d'accès -> email
refresh = {}     # refresh token -> {"email", "revoked"}
challenges = {}  # challenge 2FA -> email
counter = [0]

SET_COOKIE = "atlas_refresh={}; path=/; secure; samesite=strict; httponly"
DELETE_COOKIE = "atlas_refresh=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure; samesite=strict; httponly"


def issue_access(email):
    counter[0] += 1
    token = f"mock-{email}-{counter[0]}"
    tokens[token] = email
    return token


def issue_refresh(email):
    value = secrets.token_urlsafe(24)
    refresh[value] = {"email": email, "revoked": False}
    return SET_COOKIE.format(value)


def redact(body):
    if isinstance(body, dict):
        return {k: ("***" if k.lower() in ("password", "username") else v) for k, v in body.items()}
    return body


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def send(self, status, payload=None, cookies=()):
        self.status = status
        data = b"" if payload is None or status == 204 else json.dumps(payload).encode()
        self.send_response(status)
        if data:
            self.send_header("Content-Type", "application/json")
        for cookie in cookies:
            self.send_header("Set-Cookie", cookie)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        if data:
            self.wfile.write(data)

    def handle_any(self):
        url = urlparse(self.path)
        query = parse_qs(url.query)
        length = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(length) if length else b""
        try:
            body = json.loads(raw) if raw else None
        except ValueError:
            body = None
        auth = self.headers.get("Authorization")
        cookie = self.headers.get("Cookie")
        with lock:
            self.status = None
            self.route(url.path, query, body if isinstance(body, dict) else {}, auth, cookie)
            if url.path != "/__ready":
                with open(log_path, "a", encoding="utf-8") as f:
                    f.write(json.dumps({"method": self.command, "path": url.path, "status": self.status,
                                        "auth": auth, "cookie": bool(cookie), "body": redact(body)}) + "\n")

    def bearer_email(self, auth):
        if not auth or not auth.startswith("Bearer "):
            return None
        email = tokens.get(auth[len("Bearer "):].strip())
        if email is None or users.get(email, {}).get("deleted"):
            return None
        return email

    def route(self, path, query, body, auth, cookie):
        method = self.command
        cookie_value = None
        for part in (cookie or "").split(";"):
            key, _, value = part.strip().partition("=")
            if key == "atlas_refresh":
                cookie_value = value

        if path == "/__ready":
            return self.send(200, {"ok": True})
        if path == "/auth/register" and method == "POST":
            email, password = str(body.get("email", "")), str(body.get("password", ""))
            if "@" not in email or len(password) < 10:
                return self.send(400, {"code": "validation"})
            users[email] = {"twofa": False, "deleted": False, "connected": False}
            return self.send(200, {"message": "ok"})
        if path == "/dev/verification-token":
            email = query.get("email", [""])[0]
            if email not in users:
                return self.send(404, {"code": "dev.not_found"})
            return self.send(200, {"userId": "u-" + email, "token": "tok"})
        if path == "/auth/verify-email":
            return self.send(200, {"message": "ok"})
        if path == "/auth/login" and method == "POST":
            email = str(body.get("email", ""))
            user = users.get(email)
            if not user or user["deleted"]:
                return self.send(401, {"code": "users.invalid_credentials"})
            if user["twofa"]:
                challenge = secrets.token_hex(8)
                challenges[challenge] = email
                return self.send(200, {"twoFactorRequired": True, "challengeToken": challenge})
            return self.send(200, {"accessToken": issue_access(email)}, [issue_refresh(email)])
        if path == "/auth/refresh" and method == "POST":
            if CFG.get("refresh_status"):
                return self.send(CFG["refresh_status"], {"code": "users.invalid_refresh_token"}, [DELETE_COOKIE])
            entry = refresh.get(cookie_value or "")
            if not entry or entry["revoked"]:
                return self.send(401, {"code": "users.invalid_refresh_token"}, [DELETE_COOKIE])
            entry["revoked"] = True
            return self.send(200, {"accessToken": issue_access(entry["email"])}, [issue_refresh(entry["email"])])
        if path == "/auth/logout" and method == "POST":
            if CFG.get("revoke_on_logout", True) and cookie_value in refresh:
                refresh[cookie_value]["revoked"] = True
            return self.send(204, None, [DELETE_COOKIE])
        if path == "/auth/2fa/verify" and method == "POST":
            if CFG.get("verify2fa_status"):
                return self.send(CFG["verify2fa_status"], {"code": "users.invalid_two_factor_code"})
            email = challenges.pop(str(body.get("challengeToken", "")), None)
            if not email:
                return self.send(401, {"code": "users.invalid_challenge"})
            return self.send(200, {"accessToken": issue_access(email)}, [issue_refresh(email)])

        email = self.bearer_email(auth)
        if email is None:
            return self.send(401)
        user = users[email]
        if path == "/auth/2fa/setup":
            return self.send(200, {"secret": "JBSWY3DPEHPK3PXP", "provisioningUri": "otpauth://mock"})
        if path == "/auth/2fa/enable":
            user["twofa"] = True
            return self.send(200, {"recoveryCodes": ["a", "b"]})
        if path == "/auth/2fa/disable":
            user["twofa"] = False
            return self.send(204)
        if path == "/account" and method == "DELETE":
            user["deleted"] = True
            return self.send(204)
        if path == "/account/export":
            return self.send(200, {"email": email})
        if path == "/inpi/connection":
            if method == "POST":
                status = CFG.get("connect_status", 204)
                user["connected"] = status == 204
                return self.send(status, None if status == 204 else
                                 {"code": "inpi.invalid_credentials", "title": "inpi.invalid_credentials"})
            if method == "DELETE":
                user["connected"] = False
                return self.send(204)
            return self.send(200, {"connected": user["connected"]})
        if path.startswith("/trademarks") or path.startswith("/patents"):
            if not user["connected"]:
                return self.send(409, {"code": "inpi.not_connected", "title": "inpi.not_connected"})
            code = CFG.get("pi_code", "inpi.invalid_credentials")
            return self.send(CFG.get("pi_status", 400), {"code": code, "title": code})
        if path.startswith("/companies"):
            if not user["connected"]:
                return self.send(409, {"code": "inpi.not_connected", "title": "inpi.not_connected"})
            return self.send(200, {"items": [], "totalCount": 0})
        if path == "/search-history":
            return self.send(200, [])
        return self.send(200, {})

    do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = handle_any


ThreadingHTTPServer(("127.0.0.1", port), Handler).serve_forever()
