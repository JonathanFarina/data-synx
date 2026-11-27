#!/usr/bin/env bash
# Generates the Swift code for the agent's local API (datasynx.agent.v1, F-8.18) from the same .proto the agent serves.
# The output is committed, so building the app needs no protoc; CI's macOS job runs this with --check to prove it's
# current (a stale copy fails the build).
#
#   native/macos/generate-protos.sh [--check]
#
# Needs: brew install protobuf swift-protobuf protoc-gen-grpc-swift
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
protos="$root/src/DataSynx.Protocol/Protos"
out="$root/native/macos/DataSynxKit/Sources/DataSynxAgentAPI"
for tool in protoc protoc-gen-swift protoc-gen-grpc-swift-2; do
  command -v "$tool" > /dev/null || { echo "$tool is missing: brew install protobuf swift-protobuf protoc-gen-grpc-swift" >&2; exit 2; }
done

target="$out"
if [[ "${1:-}" == "--check" ]]; then
  target="$(mktemp -d)"
  trap 'rm -rf "$target"' EXIT
fi

rm -f "$target"/*.pb.swift "$target"/*.grpc.swift
protoc -I "$protos" \
  --swift_out="$target" --swift_opt=Visibility=Public --swift_opt=FileNaming=DropPath \
  --grpc-swift-2_out="$target" --grpc-swift-2_opt=Visibility=Public,Client=true,Server=true,FileNaming=DropPath \
  datasynx/agent/v1/agent.proto

if [[ "${1:-}" == "--check" ]]; then
  diff -r -x '*.md' "$out" "$target" > /dev/null || { echo "The Swift agent API is out of date: run native/macos/generate-protos.sh" >&2; exit 1; }
  echo "The Swift agent API is current."
fi
