#!/bin/sh
# certbot 签发 / 续期成功后由 certbot 自动调用：把证书复制给 Nginx 容器并热加载。
# certbot 会提供环境变量 RENEWED_LINEAGE（证书所在目录）。
set -eu

DEPLOY_DIR="$(cd "$(dirname "$0")/.." && pwd)"
CERT_DIR="$DEPLOY_DIR/certs"

mkdir -p "$CERT_DIR"
cp "$RENEWED_LINEAGE/fullchain.pem" "$CERT_DIR/fullchain.pem"
cp "$RENEWED_LINEAGE/privkey.pem" "$CERT_DIR/privkey.pem"
chmod 600 "$CERT_DIR/privkey.pem"

# 容器还没启动时不算失败，下次启动会直接读到新证书
docker exec musespace-web nginx -s reload || echo "[musespace] nginx reload skipped (container not running?)"
echo "[musespace] certificate deployed to $CERT_DIR"
