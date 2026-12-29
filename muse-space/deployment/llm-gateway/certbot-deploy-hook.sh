#!/bin/sh
# Installed to /etc/letsencrypt/renewal-hooks/deploy/. certbot runs it after every
# successful renewal; the gateway notices the new files and reloads them itself.
set -eu

LINEAGE="${RENEWED_LINEAGE:-/etc/letsencrypt/live/musespace-ip}"
[ "$(basename "$LINEAGE")" = musespace-ip ] || exit 0

DEST=/opt/musespace-llm-gateway/tls
install -d -o root -g musespace-gateway -m 0750 "$DEST"
for name in privkey.pem fullchain.pem; do
    install -o root -g musespace-gateway -m 0640 "$LINEAGE/$name" "$DEST/$name.new"
    mv -f "$DEST/$name.new" "$DEST/$name"
done
echo "[llm-gateway] certificate installed to $DEST"
