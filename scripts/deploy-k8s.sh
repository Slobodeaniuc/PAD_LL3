#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

# Use KUBECONFIG to select the intended cluster explicitly when running in a lab.
kubectl config current-context
kubectl apply -k k8s/
kubectl -n pad-lab3 wait --for=condition=complete job/mongo-rs-init --timeout=300s
for resource in statefulset/mongo-rs0 statefulset/mongo-rs1 statefulset/mongo-rs2 \
  deployment/consul deployment/redis deployment/api-1 deployment/api-2 deployment/api-3 \
  deployment/gateway deployment/mongo-ui-shard0; do
  kubectl -n pad-lab3 rollout status "$resource" --timeout=180s
done
kubectl -n pad-lab3 get pods,pvc
echo "Gateway: kubectl -n pad-lab3 port-forward service/gateway 18000:8080"
