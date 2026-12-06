#!/usr/bin/env python3
"""Publish this fork to GitHub: create the repo if needed, push main, create a Release and
upload the ready-to-run zip.

Usage:
    set GITHUB_TOKEN=ghp_xxx              (Windows cmd)
    $env:GITHUB_TOKEN="ghp_xxx"           (PowerShell)
    python tools/publish-github.py --repo sf6-mod-viewer-autocam

    # or with an explicit token file / zip:
    python tools/publish-github.py --owner alice --repo sf6-mod-viewer-autocam \
        --token-file ..\\github_token.txt --zip release/SF6ModViewer-1.4.0-win-x64.zip

The token needs the "repo" scope (classic) or Contents: Read/Write + Administration: Read/Write
(fine-grained, on your own account). Pushing .github/workflows also needs the "workflow" scope.
"""
import argparse
import base64
import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.request

API = "https://api.github.com"
UPLOADS = "https://uploads.github.com"


def call(method, url, token, payload=None, raw=None, content_type=None):
    req = urllib.request.Request(url, method=method)
    req.add_header("Authorization", "Bearer " + token)
    req.add_header("Accept", "application/vnd.github+json")
    req.add_header("User-Agent", "sf6-mod-viewer-fork")
    body = None
    if raw is not None:
        body = raw
        req.add_header("Content-Type", content_type or "application/octet-stream")
    elif payload is not None:
        body = json.dumps(payload).encode("utf-8")
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, body, timeout=600) as resp:
            data = resp.read()
            return resp.status, (json.loads(data) if data else {})
    except urllib.error.HTTPError as e:
        data = e.read()
        try:
            parsed = json.loads(data) if data else {}
        except Exception:
            parsed = {"message": data.decode("utf-8", "replace")}
        return e.code, parsed


def run(cmd, token=None, check=True):
    env = os.environ.copy()
    if token:
        basic = base64.b64encode(("x-access-token:" + token).encode()).decode()
        cmd = cmd[:1] + [
            "-c", "http.sslBackend=openssl",
            "-c", 'http.extraheader=AUTHORIZATION: basic ' + basic,
        ] + cmd[1:]
    print("+ " + " ".join(cmd))
    p = subprocess.run(cmd, env=env, text=True, capture_output=True)
    if p.stdout.strip():
        print(p.stdout.strip())
    if p.stderr.strip():
        print(p.stderr.strip(), file=sys.stderr)
    if check and p.returncode != 0:
        raise SystemExit(f"command failed: {' '.join(cmd)}")
    return p


def main():
    here = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    ap = argparse.ArgumentParser()
    ap.add_argument("--owner", help="GitHub user/org (default: the token's user)")
    ap.add_argument("--repo", required=True, help="repository name, e.g. sf6-mod-viewer-autocam")
    ap.add_argument("--token-file", help="file containing the token (default: $GITHUB_TOKEN)")
    ap.add_argument("--zip", help="release zip (default: newest release/*-win-x64.zip)")
    ap.add_argument("--name", default="SF6 Mod Viewer — Auto Camera fork",
                    help="repository description")
    ap.add_argument("--private", action="store_true", help="create a private repository")
    ap.add_argument("--no-release", action="store_true", help="push only, do not create a Release")
    args = ap.parse_args()

    token = os.environ.get("GITHUB_TOKEN", "").strip()
    if args.token_file:
        token = open(args.token_file, encoding="utf-8").read().strip()
    if not token:
        raise SystemExit("No token: set GITHUB_TOKEN or pass --token-file")

    status, me = call("GET", API + "/user", token)
    if status != 200:
        raise SystemExit(f"Token rejected ({status}): {me}")
    owner = args.owner or me["login"]
    print(f"user: {me['login']}    repo: {owner}/{args.repo}")

    status, body = call("POST", API + "/user/repos", token, {
        "name": args.repo, "description": args.name, "private": bool(args.private),
        "has_issues": True, "has_wiki": False, "has_projects": False,
        "auto_init": False,
    })
    if status in (200, 201):
        print("repository created:", body.get("html_url"))
    elif status == 422:
        print("repository already exists, reusing it")
    else:
        raise SystemExit(f"create repo failed ({status}): {body}")

    url = f"https://github.com/{owner}/{args.repo}.git"
    if not os.path.isdir(os.path.join(here, ".git")):
        run(["git", "init"], token)
        run(["git", "branch", "-M", "main"])
    if not run(["git", "config", "user.email"], token, check=False).stdout.strip():
        run(["git", "config", "user.email", "noreply@users.noreply.github.com"], token)
    if not run(["git", "config", "user.name"], token, check=False).stdout.strip():
        run(["git", "config", "user.name", owner], token)
    run(["git", "add", "-A"], token)
    if run(["git", "diff", "--cached", "--quiet"], token, check=False).returncode != 0:
        run(["git", "commit", "-m", "SF6 Mod Viewer fork: auto camera (follow + orbit)"], token)
    remotes = run(["git", "remote"], token, check=False).stdout
    if "origin" in remotes.split():
        run(["git", "remote", "set-url", "origin", url], token)
    else:
        run(["git", "remote", "add", "origin", url], token)
    run(["git", "push", "-u", "origin", "main"], token)

    if args.no_release:
        return

    csproj = os.path.join(here, "src", "SF6Viewer.App", "SF6Viewer.App.csproj")
    version = re.search(r"<Version>([^<]+)</Version>", open(csproj, encoding="utf-8").read()).group(1)
    tag = "v" + version

    zip_path = args.zip
    if not zip_path:
        rel = os.path.join(here, "release")
        zips = sorted((os.path.join(rel, f) for f in os.listdir(rel) if f.endswith("-win-x64.zip"))) if os.path.isdir(rel) else []
        if not zips:
            raise SystemExit("No release zip: run build-release.ps1 first or pass --zip")
        zip_path = zips[-1]
    if not os.path.isabs(zip_path):
        zip_path = os.path.join(here, zip_path)
    asset_name = os.path.basename(zip_path)

    status, rel = call("POST", f"{API}/repos/{owner}/{args.repo}/releases", token, {
        "tag_name": tag, "target_commitish": "main", "name": tag,
        "body": "Ready-to-run build (no compilation needed). See CHANGELOG.md for the changes.",
        "draft": False, "prerelease": False,
    })
    if status not in (200, 201):
        status, rel = call("GET", f"{API}/repos/{owner}/{args.repo}/releases/tags/{tag}", token)
        if status != 200:
            raise SystemExit(f"create release failed: {rel}")
        print("release already exists, reusing it")

    upload_url = rel["upload_url"].split("{")[0]
    with open(zip_path, "rb") as f:
        raw = f.read()
    status, asset = call("POST", f"{upload_url}?name={asset_name}", token, raw=raw,
                         content_type="application/zip")
    if status in (200, 201):
        print("uploaded:", asset.get("browser_download_url"))
    elif status == 422:
        print("asset already exists, skipping upload (delete it on GitHub to replace it)")
    else:
        raise SystemExit(f"upload failed ({status}): {asset}")
    print("release page:", rel.get("html_url"))
    print(f"update check in the app reads {owner}/{args.repo} — make sure Updater.cs says the same.")


if __name__ == "__main__":
    main()
