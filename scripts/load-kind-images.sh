#!/usr/bin/env bash
set -euo pipefail

cluster="${1:-pad-lab3}"
platform="${IMAGE_PLATFORM:-linux/amd64}"
archive=$(mktemp "${TMPDIR:-/tmp}/pad-kind-images.XXXXXXXX.tar")
trap 'rm -f "$archive"' EXIT

docker image inspect warehouse-node:latest warehouse-gateway:latest >/dev/null
for image in mongo:7 redis:7-alpine hashicorp/consul:1.15 mongo-express:1.0.2-20; do
  if ! docker image inspect "$image" >/dev/null 2>&1; then
    docker pull --platform "$platform" "$image"
  fi
done

# Export one platform: Docker's containerd image store may otherwise retain an OCI
# index whose other platform manifests are absent, which kind cannot import.
docker save --platform "$platform" --output "$archive" \
  warehouse-node:latest warehouse-gateway:latest mongo:7 redis:7-alpine \
  hashicorp/consul:1.15 mongo-express:1.0.2-20
kind load image-archive "$archive" --name "$cluster"
