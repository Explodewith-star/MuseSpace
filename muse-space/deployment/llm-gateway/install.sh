#!/usr/bin/env bash
# Installs the MuseSpace LLM gateway on a Linux host with systemd and python3.
# gateway.env (secrets) and keys.txt (key hashes) are server-private and are
# not part of the repository; pass them in the same directory when bootstrapping
# a new host, or create them on the host before re-running this script.
set -euo pipefail

SRC="$(cd "$(dirname "$0")" && pwd)"
DEST=/opt/musespace-llm-gateway
SERVICE=musespace-llm-gateway

sudo mkdir -p "$DEST"
if ! getent group musespace-gateway >/dev/null; then
  sudo groupadd --system musespace-gateway
fi
if ! id musespace-gateway >/dev/null 2>&1; then
  sudo useradd --system --gid musespace-gateway --no-create-home --home-dir "$DEST" --shell /usr/sbin/nologin musespace-gateway
fi

sudo install -o root -g musespace-gateway -m 0640 "$SRC/gateway.py" "$DEST/gateway.py"
sudo install -o root -g musespace-gateway -m 0640 "$SRC/issue_key.py" "$DEST/issue_key.py"
if [ -f "$SRC/gateway.env" ]; then
  sudo install -o root -g musespace-gateway -m 0640 "$SRC/gateway.env" "$DEST/gateway.env"
fi
if [ -f "$SRC/keys.txt" ] && [ ! -f "$DEST/keys.txt" ]; then
  sudo install -o root -g musespace-gateway -m 0640 "$SRC/keys.txt" "$DEST/keys.txt"
fi
if [ ! -f "$DEST/gateway.env" ] || [ ! -f "$DEST/keys.txt" ]; then
  sudo chown root:musespace-gateway "$DEST"
  sudo chmod 0750 "$DEST"
  echo "missing $DEST/gateway.env or $DEST/keys.txt:" >&2
  echo "  1) copy gateway.env.example to $DEST/gateway.env, fill secrets, chmod 640 root:musespace-gateway" >&2
  echo "  2) run 'sudo python3 $DEST/issue_key.py <name>' to create $DEST/keys.txt" >&2
  echo "  3) re-run this script" >&2
  exit 1
fi
sudo chown root:musespace-gateway "$DEST"
sudo chmod 0750 "$DEST"

# Give the public HTTPS listener a readable copy of the server certificate, now and after renewals.
if sudo test -d /etc/letsencrypt/live/musespace-ip; then
  sudo install -d -o root -g root -m 0755 /etc/letsencrypt/renewal-hooks/deploy
  sudo install -o root -g root -m 0755 "$SRC/certbot-deploy-hook.sh" /etc/letsencrypt/renewal-hooks/deploy/musespace-llm-gateway.sh
  sudo /etc/letsencrypt/renewal-hooks/deploy/musespace-llm-gateway.sh
fi

sudo install -o root -g root -m 0644 "$SRC/musespace-llm-gateway.service" /etc/systemd/system/musespace-llm-gateway.service
sudo systemctl daemon-reload
sudo systemctl enable "$SERVICE"
sudo systemctl restart "$SERVICE"
sleep 1
sudo systemctl --no-pager --full status "$SERVICE" | head -20
