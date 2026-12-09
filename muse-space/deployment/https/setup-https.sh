#!/bin/sh
# 在服务器上执行一次：安装 certbot、申请 Let's Encrypt IP 证书、配置自动续期。
#
# 前提：
#   1. 云厂商安全组已放行 80 和 443 入站
#   2. musespace-web 容器已用带 443 的新镜像 / 新 compose 启动（80 端口要能访问 /.well-known/acme-challenge/）
#
# 用法（在服务器上，需要 sudo）：
#   sudo PUBLIC_IP=152.136.11.140 PROXY=http://127.0.0.1:7890 sh setup-https.sh
#
# PROXY 可选：用于下载 certbot 以及访问 Let's Encrypt API（国内服务器直连可能很慢）。
# 证书校验时 Let's Encrypt 是直接访问本机 80 端口，不走代理。
set -eu

PUBLIC_IP="${PUBLIC_IP:?请设置 PUBLIC_IP，例如 PUBLIC_IP=152.136.11.140}"
PROXY="${PROXY:-}"

HTTPS_DIR="$(cd "$(dirname "$0")" && pwd)"
DEPLOY_DIR="$(cd "$HTTPS_DIR/.." && pwd)"
WEBROOT="$DEPLOY_DIR/acme-webroot"
VENV=/opt/certbot

if [ -n "$PROXY" ]; then
    export HTTP_PROXY="$PROXY" HTTPS_PROXY="$PROXY"
fi

mkdir -p "$WEBROOT" "$DEPLOY_DIR/certs"
chmod +x "$HTTPS_DIR/certbot-deploy-hook.sh"

# 1) 安装 certbot（IP 证书的 webroot 验证需要 >= 5.4，系统自带的版本太老）
if [ ! -x "$VENV/bin/certbot" ]; then
    apt-get install -y python3-venv
    python3 -m venv "$VENV"
fi
# 服务器默认的 pip 源是腾讯云内网镜像（mirrors.tencentyun.com），经代理访问不通；
# 指定了代理时改用官方源，没指定代理就沿用默认镜像。
PIP_INDEX_ARGS=""
if [ -n "$PROXY" ]; then
    PIP_INDEX_ARGS="--index-url https://pypi.org/simple"
fi
# shellcheck disable=SC2086
"$VENV/bin/pip" install --quiet --upgrade $PIP_INDEX_ARGS 'certbot>=5.4'
"$VENV/bin/certbot" --version

# 2) 申请证书（IP 证书只能用 shortlived 配置，有效期约 6 天）
"$VENV/bin/certbot" certonly \
    --non-interactive --agree-tos --register-unsafely-without-email \
    --preferred-profile shortlived \
    --webroot --webroot-path "$WEBROOT" \
    --ip-address "$PUBLIC_IP" \
    --cert-name musespace-ip \
    --deploy-hook "$HTTPS_DIR/certbot-deploy-hook.sh"

# 3) 自动续期（systemd timer，每天两次；certbot 只会在需要时才真正续期）
sed "s#@CERTBOT@#$VENV/bin/certbot#g; s#@PROXY@#$PROXY#g" "$HTTPS_DIR/musespace-certbot-renew.service" \
    > /etc/systemd/system/musespace-certbot-renew.service
cp "$HTTPS_DIR/musespace-certbot-renew.timer" /etc/systemd/system/musespace-certbot-renew.timer
systemctl daemon-reload
systemctl enable --now musespace-certbot-renew.timer

echo
echo "完成。证书: $DEPLOY_DIR/certs/  自动续期: systemctl list-timers musespace-certbot-renew.timer"
