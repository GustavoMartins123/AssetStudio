#!/usr/bin/env bash
# Run from the repository root after building AssetStudio.Tests in Release.
set -euo pipefail
export ASSETSTUDIO_EGL_CASES="${ASSETSTUDIO_EGL_CASES:-$(mktemp -d)}"
mkdir -p "$ASSETSTUDIO_EGL_CASES"
ASSETSTUDIO_EGL_CASES=$(cd "$ASSETSTUDIO_EGL_CASES" && pwd)
echo "Shader conformance output: $ASSETSTUDIO_EGL_CASES"
dotnet test AssetStudio.Tests/AssetStudio.Tests.csproj -c Release --no-build \
  --filter 'FullyQualifiedName~EglShaderSamplesTests|FullyQualifiedName~GlslLayoutTests' \
  -m:2 /p:BuildInParallel=false /p:UseSharedCompilation=false --disable-build-servers \
  -- RunConfiguration.MaxCpuCount=2 xUnit.MaxParallelThreads=2
cc -std=c11 -Wall -Wextra -Werror -O2 tools/ShaderConformance/egl.c -ldl -lm -o "$ASSETSTUDIO_EGL_CASES/egl-check"
cd "$ASSETSTUDIO_EGL_CASES"
export EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1
./egl-check gl mesa | tee mesa-gl.txt
./egl-check gl mesa sensitivity | tee mesa-negative.txt
MESA_GLES_VERSION_OVERRIDE=3.1 ./egl-check es31 mesa | tee mesa-es31.txt
MESA_GLES_VERSION_OVERRIDE=3.0 ./egl-check es30 mesa | tee mesa-es30.txt
