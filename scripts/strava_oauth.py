#!/usr/bin/env python3
"""One-time Strava OAuth for the portfolio sync.

Reads STRAVA_CLIENT_ID and STRAVA_CLIENT_SECRET from an env file, opens the
Strava authorize URL on http://localhost:3000/callback, exchanges the code for
a refresh token, and saves STRAVA_REFRESH_TOKEN + STRAVA_ATHLETE_ID back into
the same env file. Secrets are never printed.

Usage:
  python3 scripts/strava_oauth.py --env-file /path/to/.env.local
"""

from __future__ import annotations

import argparse
import http.server
import json
import os
import pathlib
import secrets
import socket
import sys
import threading
import urllib.parse
import urllib.request

PORT = 3000
REDIRECT = f"http://localhost:{PORT}/callback"
SCOPE = "activity:read_all"


def read_env(path: pathlib.Path) -> dict[str, str]:
    data: dict[str, str] = {}
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        data[key.strip()] = value.strip()
    return data


def write_env(path: pathlib.Path, updates: dict[str, str]) -> None:
    lines = path.read_text(encoding="utf-8").splitlines()
    out: list[str] = []
    seen: set[str] = set()
    for line in lines:
        if "=" in line and not line.strip().startswith("#"):
            key = line.split("=", 1)[0].strip()
            if key in updates:
                out.append(f"{key}={updates[key]}")
                seen.add(key)
                continue
        out.append(line)
    for key, value in updates.items():
        if key not in seen:
            out.append(f"{key}={value}")
    path.write_text("\n".join(out) + "\n", encoding="utf-8")
    os.chmod(path, 0o600)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--env-file", required=True)
    args = parser.parse_args()
    env_path = pathlib.Path(args.env_file).expanduser()

    env = read_env(env_path)
    client_id = env.get("STRAVA_CLIENT_ID") or os.environ.get("STRAVA_CLIENT_ID", "")
    client_secret = env.get("STRAVA_CLIENT_SECRET") or os.environ.get("STRAVA_CLIENT_SECRET", "")
    if not client_id or not client_secret:
        print("STRAVA_CLIENT_ID and STRAVA_CLIENT_SECRET must be set in the env file", file=sys.stderr)
        return 1

    state = secrets.token_hex(16)
    result: dict[str, str | None] = {"code": None, "state": None, "error": None}
    done = threading.Event()

    class Handler(http.server.BaseHTTPRequestHandler):
        def do_GET(self) -> None:  # noqa: N802
            parsed = urllib.parse.urlparse(self.path)
            if parsed.path != "/callback":
                self.send_response(404)
                self.end_headers()
                return
            query = urllib.parse.parse_qs(parsed.query)
            result["code"] = query.get("code", [None])[0]
            result["state"] = query.get("state", [None])[0]
            result["error"] = query.get("error", [None])[0]
            body = b"<h2>Strava connected.</h2><p>You can close this tab and go back to Freebuff.</p>"
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            done.set()

        def log_message(self, *_: object) -> None:
            return

    servers = []
    for family, host in ((socket.AF_INET, "127.0.0.1"), (socket.AF_INET6, "::1")):
        server_class = type(
            "CallbackServer",
            (http.server.ThreadingHTTPServer,),
            {"address_family": family, "allow_reuse_address": True},
        )
        try:
            server = server_class((host, PORT), Handler)
            threading.Thread(target=server.serve_forever, daemon=True).start()
            servers.append(server)
        except OSError:
            pass
    if not servers:
        print(f"Could not listen on port {PORT}", file=sys.stderr)
        return 1

    params = urllib.parse.urlencode(
        {
            "client_id": client_id,
            "redirect_uri": REDIRECT,
            "response_type": "code",
            "approval_prompt": "auto",
            "scope": SCOPE,
            "state": state,
        }
    )
    auth_url = f"https://www.strava.com/oauth/authorize?{params}"
    print(f"AUTH_URL={auth_url}", flush=True)
    print(f"Waiting for the Strava callback on {REDIRECT} ...", flush=True)

    if not done.wait(timeout=600):
        print("Timed out waiting for the Strava callback", file=sys.stderr)
        return 1
    for server in servers:
        server.shutdown()

    if result["error"] or not result["code"]:
        print(f"Strava did not authorize: {result['error'] or 'no code'}", file=sys.stderr)
        return 1
    if result["state"] != state:
        print("State mismatch in callback", file=sys.stderr)
        return 1

    data = urllib.parse.urlencode(
        {
            "client_id": client_id,
            "client_secret": client_secret,
            "code": result["code"],
            "grant_type": "authorization_code",
        }
    ).encode("utf-8")
    request = urllib.request.Request("https://www.strava.com/oauth/token", data=data, method="POST")
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            token = json.loads(response.read().decode("utf-8"))
    except Exception as exc:  # noqa: BLE001
        print(f"Token exchange failed: {exc}", file=sys.stderr)
        return 1

    refresh_token = token.get("refresh_token", "")
    athlete_id = (token.get("athlete") or {}).get("id")
    if not refresh_token or not athlete_id:
        print("Strava token response is missing refresh_token or athlete id", file=sys.stderr)
        return 1

    write_env(env_path, {"STRAVA_REFRESH_TOKEN": refresh_token, "STRAVA_ATHLETE_ID": str(athlete_id)})
    print(f"TOKEN_OK athlete_id={athlete_id} refresh_token_saved=yes", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
