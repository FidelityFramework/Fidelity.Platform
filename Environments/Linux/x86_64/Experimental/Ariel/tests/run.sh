#!/usr/bin/env bash
set -euo pipefail
ariel_test_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
ariel_project_root="$(cd -- "$ariel_test_dir/../../../../../.." && pwd)"
ariel_composer_dll="${ARIEL_COMPOSER_DLL:-$ariel_project_root/../Composer/src/bin/Debug/net10.0/Composer.dll}"
ariel_output="$ariel_test_dir/targets/ariel-lifecycle"
ariel_admission_dll="$ariel_project_root/tests/Admission/bin/Debug/net10.0/Admission.Tests.dll"
if [ ! -f "$ariel_admission_dll" ]; then
    echo "Admission.Tests.dll not found at $ariel_admission_dll; build tests/Admission/Admission.Tests.fsproj under a Bozzetto lease first." >&2
    exit 1
fi
dotnet "$ariel_admission_dll" --ariel-lifecycle
dotnet "$ariel_composer_dll" compile "$ariel_test_dir/Ariel.Experimental.fidproj" \
    --output "$ariel_output" --keep-intermediates
timeout 30 "$ariel_output"
