#!/usr/bin/env bash
# One-shot local gate: build, selftest, verify, stress.
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet build DeepSeekHarnessBridge.sln --nologo
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --selftest --output selftest.log | grep 'SELFTEST PASS'
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --verify   --output verify.log   | grep 'VERIFY SUMMARY'
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --stress   --output stress.log   | grep 'STRESS SUMMARY'
