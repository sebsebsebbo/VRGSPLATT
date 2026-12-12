#!/bin/sh
# VRGSPLATT macOS: SCAN training, the Mac equivalent of `run-pipeline.ps1 <session> -SkipPull -Train` (Windows).
# prepare -> COLMAP (pose refinement) -> Brush, with the same arguments. The "==> " lines drive the app's progress bar.
# usage: scan-train.sh <vrgsplatt> <brush_app> <session-dir> <dataset-dir>      (COLMAP_PATH is set by the app)
set -e
V="$1"; B="$2"; SESSION="$3"; DS="$4"
STEPS=50000
GROWTH=$((STEPS / 2))

if [ ! -f "$SESSION/frames.jsonl" ]; then echo "Session not found or incomplete: $SESSION"; exit 1; fi
mkdir -p "$(dirname "$DS")"
echo "    session: $(basename "$SESSION")"

echo "==> Prepare dataset"
"$V" prepare "$SESSION" --out "$DS" --drop-blurry 0.25

echo "==> COLMAP with pose refinement (a few minutes)"
"$V" colmap "$DS" --refine

if [ ! -f "$DS/transforms.json" ]; then echo "No prepared dataset at $DS"; exit 1; fi
echo "==> Training with Brush ($STEPS steps)"
"$B" "$DS" --total-steps "$STEPS" --growth-stop-iter "$GROWTH" --opac-loss-weight 1e-8 \
    --max-resolution 2048 --export-every "$STEPS" --export-path "$DS/export" --export-name 'splat_{iter}.ply'
echo "Splat: $DS/export/splat_$STEPS.ply"
