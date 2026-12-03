#!/usr/bin/env bash
set -euo pipefail

source_dir="$1"
shift
for patch_file in "$@"; do
  if git -C "$source_dir" apply --reverse --check "$patch_file" 2>/dev/null; then
    continue
  fi

  if git -C "$source_dir" apply --check "$patch_file" 2>/dev/null; then
    git -C "$source_dir" apply "$patch_file"
  elif ! sed 's/\r$//' "$patch_file" | git -C "$source_dir" apply --reverse --check - 2>/dev/null; then
    sed 's/\r$//' "$patch_file" | git -C "$source_dir" apply -
  fi
done
