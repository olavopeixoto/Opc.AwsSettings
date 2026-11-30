#!/usr/bin/env bash
# Runs the whole test suite, including the end-to-end tests, against a throwaway AWS Emulator
# (https://github.com/aws/aws-emulator) in Docker. Nothing here talks to real AWS.
#
#   scripts/test-e2e.sh                 # all tests
#   scripts/test-e2e.sh --filter-trait "Category=E2E"   # extra arguments go to the test runner
#
# On Linux the tests run on the host. Elsewhere (macOS, Windows) .NET cannot be told to trust the emulator's
# per-run certificate without changing the system trust store, so the tests run in a .NET SDK container that
# shares the emulator container's network.
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
port="${E2E_PORT:-9297}"
name="opc-awssettings-emulator-$port"
image="opc-awssettings-aws-emulator"
sdk_image="mcr.microsoft.com/dotnet/sdk:11.0"
configuration="${CONFIGURATION:-Debug}"  # CI passes Release to reuse its build
emulator_dir="$HOME/.aws/emulator/$port"

# Always the latest emulator release; --pull/--no-cache when E2E_REBUILD=1
build_args=()
[[ "${E2E_REBUILD:-0}" == "1" ]] && build_args=(--pull --no-cache)
docker build ${build_args[@]+"${build_args[@]}"} -q -t "$image" "$repo/tests/emulator" >/dev/null

mkdir -p "$emulator_dir"  # before docker run, otherwise Docker creates it owned by root
user_args=()
[[ "$(uname -s)" == "Linux" ]] && user_args=(--user "$(id -u):$(id -g)")

docker rm -f "$name" >/dev/null 2>&1 || true
docker run -d --rm --name "$name" ${user_args[@]+"${user_args[@]}"} \
  --cap-drop ALL --security-opt no-new-privileges --read-only \
  -e EMULATOR_TELEMETRY=off \
  -p "127.0.0.1:$port:$port" \
  -v "$emulator_dir:/home/emulator/.aws/emulator/$port" \
  "$image" -p "$port" --idle-timeout 1800 >/dev/null
trap 'docker stop "$name" >/dev/null 2>&1 || true' EXIT

healthy=false
for _ in $(seq 60); do
  curl -sf --cacert "$emulator_dir/ca.pem" "https://127.0.0.1:$port/__admin/health" >/dev/null 2>&1 && { healthy=true; break; }
  sleep 1
done
$healthy || { echo "AWS Emulator did not become healthy" >&2; docker logs "$name" >&2; exit 1; }

# Keep real credentials away from the tests: the SDK only ever sees the emulator's
unset AWS_ACCESS_KEY_ID AWS_SECRET_ACCESS_KEY AWS_SESSION_TOKEN AWS_PROFILE AWS_DEFAULT_PROFILE \
  AWS_WEB_IDENTITY_TOKEN_FILE AWS_ROLE_ARN AWS_ROLE_SESSION_NAME AWS_CONTAINER_CREDENTIALS_RELATIVE_URI \
  AWS_CONTAINER_CREDENTIALS_FULL_URI AWS_CONTAINER_AUTHORIZATION_TOKEN

if [[ "$(uname -s)" == "Linux" ]]; then
  dotnet build "$repo/tests/Opc.AwsSettings.Tests" -c "$configuration" -p:GeneratePackageOnBuild=false
  # SSL_CERT_FILE only for the test run: it replaces the system CAs, which restore still needs
  AWS_ENDPOINT_URL="https://127.0.0.1:$port" \
  AWS_SHARED_CREDENTIALS_FILE="$emulator_dir/emulator_credentials" \
  AWS_CONFIG_FILE="$emulator_dir/config" \
  AWS_CA_BUNDLE="$emulator_dir/ca.pem" \
  SSL_CERT_FILE="$emulator_dir/ca.pem" \
  AWS_EC2_METADATA_DISABLED=true AWS_REGION=us-east-1 AWS_DEFAULT_REGION=us-east-1 \
    dotnet test --project "$repo/tests/Opc.AwsSettings.Tests" -c "$configuration" --no-build "$@"
else
  if [[ "${E2E_REBUILD:-0}" == "1" ]] || ! docker image inspect "$sdk_image" >/dev/null 2>&1; then
    docker pull -q "$sdk_image" >/dev/null
  fi
  docker volume create opc-awssettings-nuget >/dev/null
  docker run --rm --network "container:$name" \
    -v "$repo:/src:ro" \
    -v "$emulator_dir:/emulator:ro" \
    -v opc-awssettings-nuget:/root/.nuget/packages \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    "$sdk_image" bash -euo pipefail -c '
      mkdir /work && cd /src && tar --exclude="./**/bin" --exclude="./**/obj" --exclude=./.git -cf - . | tar -xf - -C /work
      cd /work
      dotnet build tests/Opc.AwsSettings.Tests -p:GeneratePackageOnBuild=false
      AWS_ENDPOINT_URL=https://127.0.0.1:'"$port"' \
      AWS_SHARED_CREDENTIALS_FILE=/emulator/emulator_credentials \
      AWS_CONFIG_FILE=/emulator/config \
      SSL_CERT_FILE=/emulator/ca.pem \
      AWS_EC2_METADATA_DISABLED=true AWS_REGION=us-east-1 AWS_DEFAULT_REGION=us-east-1 \
        dotnet test --project tests/Opc.AwsSettings.Tests --no-build "$@"
    ' bash "$@"
fi
