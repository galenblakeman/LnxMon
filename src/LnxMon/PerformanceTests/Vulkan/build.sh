#!/usr/bin/env bash
set -euo pipefail

source_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
output=${1:?Supply an output directory}
mkdir -p "$output"
output=$(cd "$output" && pwd)
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
glslangValidator -V --vn vertex_code -o "$scratch/vertex.h" "$source_dir/workload.vert"
glslangValidator -V --vn fragment_code -o "$scratch/fragment.h" "$source_dir/workload.frag"
"${CC:-cc}" -std=c11 -O2 -Wall -Wextra -Werror -I"$scratch" \
  "$source_dir/worker.c" -o "$output/lnxmon-vulkan-worker" -lvulkan
