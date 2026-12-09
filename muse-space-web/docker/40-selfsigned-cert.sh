#!/bin/sh
# 容器启动时若没有证书，生成一张临时自签名证书，保证 Nginx 能启动。
# 真实证书由服务器上的 certbot 签发后覆盖到同一路径。
set -e

dir=/etc/nginx/certs
if [ ! -s "$dir/fullchain.pem" ] || [ ! -s "$dir/privkey.pem" ]; then
    mkdir -p "$dir"
    openssl req -x509 -nodes -newkey rsa:2048 -days 30 \
        -subj "/CN=musespace-temporary" \
        -keyout "$dir/privkey.pem" -out "$dir/fullchain.pem" 2>/dev/null
    echo "[musespace] no certificate found, generated a temporary self-signed one"
fi
