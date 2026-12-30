#!/usr/bin/env python3
"""Issue a new MuseSpace LLM gateway API key.

Usage:
    issue_key.py <name> [keys-file]

Prints the new key once and appends only its sha256 hash to the keys file.
Restart musespace-llm-gateway afterwards to activate the key.
"""
import hashlib
import os
import secrets
import sys


def main() -> None:
    if len(sys.argv) < 2 or not sys.argv[1].strip():
        raise SystemExit("usage: issue_key.py <name> [keys-file]")
    name = sys.argv[1].strip()
    if any(c in name for c in ": \t\r\n"):
        raise SystemExit("key name must not contain ':' or whitespace")
    keys_file = sys.argv[2] if len(sys.argv) > 2 else os.environ.get(
        "GATEWAY_KEYS_FILE", "/opt/musespace-llm-gateway/keys.txt"
    )

    existing = set()
    if os.path.exists(keys_file):
        with open(keys_file, "r", encoding="utf-8") as handle:
            for line in handle:
                key_name, sep, _ = line.partition(":")
                if sep:
                    existing.add(key_name.strip())
    if name in existing:
        raise SystemExit(f"key name already exists: {name}")

    token = "msk_" + secrets.token_urlsafe(32)
    digest = hashlib.sha256(token.encode("utf-8")).hexdigest()
    with open(keys_file, "a", encoding="utf-8") as handle:
        handle.write(f"{name}:{digest}\n")

    print(f"name: {name}")
    print(f"key:  {token}")
    print(f"hash appended to {keys_file}; run 'systemctl restart musespace-llm-gateway' to activate it")


if __name__ == "__main__":
    main()
