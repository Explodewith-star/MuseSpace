# ── Build Stage ──────────────────────────────────────────────────────────────
FROM node:22-alpine AS build
WORKDIR /app

# Copy package files first for layer caching
COPY package.json package-lock.json ./
RUN npm ci

# Copy source and build
COPY . .
ARG VITE_BUILD_REVISION=local
ARG VITE_FIRST_CASE_ORIGINAL_DRAFT=false
ARG VITE_FIRST_CASE_PREPARATION=false
ARG VITE_FIRST_CASE_CH1_MATERIAL_STATUS=false
ENV VITE_FIRST_CASE_CH1_MATERIAL_STATUS=${VITE_FIRST_CASE_CH1_MATERIAL_STATUS}
RUN npm run build

# ── Runtime Stage ─────────────────────────────────────────────────────────────
FROM nginx:stable-alpine AS runtime

RUN apk add --no-cache openssl

# Copy built assets
COPY --from=build /app/dist /usr/share/nginx/html

# Copy custom nginx config
COPY nginx.conf /etc/nginx/conf.d/default.conf

# 没有证书时自动生成临时自签名证书（nginx 官方镜像会执行 /docker-entrypoint.d 下的可执行脚本）
COPY docker/40-selfsigned-cert.sh /docker-entrypoint.d/40-selfsigned-cert.sh
RUN chmod +x /docker-entrypoint.d/40-selfsigned-cert.sh

EXPOSE 80 443
CMD ["nginx", "-g", "daemon off;"]
