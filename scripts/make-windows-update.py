#!/usr/bin/env python3
"""Write the Windows agent's signed update feed (update.json).

The feed is an envelope, {"manifest": base64, "signature": base64}, so the
signature covers exact bytes rather than whatever a JSON parser re-serialises.
The signature is ECDSA P-256 / SHA-256 in DER, made with openssl, and checked
against the public key the agent embeds before anything is written: a secret
that doesn't match would otherwise publish a feed every installed agent rejects.
The agent side of this is windows-agent/UpdateFeed.cs.
"""
import argparse
import base64
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--zip", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--url", required=True)
    parser.add_argument("--notes-file")
    parser.add_argument("--key-file", required=True, help="PEM private key (the secret)")
    parser.add_argument("--public-key", required=True, help="PEM public key the agent embeds")
    parser.add_argument("--out", required=True)
    args = parser.parse_args()

    match = re.fullmatch(r"1\.0\.(\d+)", args.version)
    if not match:
        sys.exit(f"version {args.version!r} is not 1.0.<build>")

    with open(args.zip, "rb") as f:
        data = f.read()

    notes = []
    if args.notes_file and os.path.exists(args.notes_file):
        with open(args.notes_file, encoding="utf-8") as f:
            notes = [line.strip() for line in f if line.strip()][:20]

    manifest = {
        "product": "RemKeysAgent-win-x64",
        "version": args.version,
        "build": int(match.group(1)),
        "commit": args.commit,
        "url": args.url,
        "sha256": hashlib.sha256(data).hexdigest(),
        "size": len(data),
        "notes": notes,
    }
    manifest_bytes = json.dumps(manifest, ensure_ascii=False, separators=(",", ":")).encode("utf-8")

    with tempfile.TemporaryDirectory() as tmp:
        manifest_path = os.path.join(tmp, "manifest.json")
        signature_path = os.path.join(tmp, "manifest.sig")
        with open(manifest_path, "wb") as f:
            f.write(manifest_bytes)
        subprocess.run(["openssl", "dgst", "-sha256", "-sign", args.key_file,
                        "-out", signature_path, manifest_path], check=True)
        subprocess.run(["openssl", "dgst", "-sha256", "-verify", args.public_key,
                        "-signature", signature_path, manifest_path], check=True)
        with open(signature_path, "rb") as f:
            signature = f.read()

    envelope = {
        "manifest": base64.b64encode(manifest_bytes).decode("ascii"),
        "signature": base64.b64encode(signature).decode("ascii"),
    }
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(envelope, f)

    print(f"update.json for build {manifest['build']}: {manifest['size']} bytes, sha256 {manifest['sha256']}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
