#!/usr/bin/env bash
# Both repositories use the same sibling checkout of Formlight Execution.
set -euo pipefail

dotnet publish ../formlight-minimcp/src/MiniMcp.Cli -c Release --no-self-contained \
  --artifacts-path artifacts/minimcp-build -o artifacts/minimcp-cli
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --minimcp artifacts/minimcp-cli/minimcp.dll
