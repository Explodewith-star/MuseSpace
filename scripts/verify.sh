#!/usr/bin/env bash
# Run from the MuseSpace checkout root, or pass its path as argument 1.
# Requires Python 3, .NET SDK 10 and Node.js 22.13+ (22.x) or 24.x.
# This build check does not start the API, migrate a database or deploy.
set -euo pipefail
cd "${1:-.}"
test -f muse-space/MuseSpace.slnx && test -f muse-space-web/package-lock.json || {
  echo "Run this script inside Explodewith-star/MuseSpace or pass its path." >&2
  exit 2
}
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 HUSKY=0
command -v dotnet >/dev/null && [[ "$(dotnet --version)" == 10.* ]] || {
  echo "Select .NET SDK 10.x in the environment." >&2
  exit 2
}
node -e 'const [major,minor]=process.versions.node.split(".").map(Number);
if (!(major===24 || (major===22 && minor>=13))) {
  console.error("Use Node.js 22.13+ (22.x) or 24.x."); process.exit(2);
}'
dotnet --version
node --version
py=python3
if [[ "${OS:-}" == Windows_NT ]]; then py=python; fi
"$py" -B -m unittest discover -s scripts -p 'test_*.py'
dotnet restore muse-space/MuseSpace.slnx --source https://api.nuget.org/v3/index.json
dotnet test muse-space/tests/MuseSpace.UnitTests/MuseSpace.UnitTests.csproj --configuration Release --no-restore
dotnet build muse-space/src/MuseSpace.Api/MuseSpace.Api.csproj --configuration Release --no-restore
(
  cd muse-space-web
  npm ci --prefer-offline --no-audit --no-fund
  npm run build
  test -s dist/index.html
)
echo "MuseSpace build checks passed. No database or deployment was used."
