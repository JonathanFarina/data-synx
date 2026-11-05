Compression samples (generated 2026-11-05 for PLAN F-1.3; no third-party content):

| File | How it was made | Expected |
|---|---|---|
| `photo.jpg` | ImageMagick `convert -size 800x600 plasma:fractal -quality 85` | incompressible (already JPEG-compressed) |
| `clip.mp4` | ffmpeg `testsrc2` + noise, 2 s, H.264 | incompressible |
| `archive.zip` | `zip -9` of `text.txt` | incompressible |
| `text.txt` | DataSynx docs and C# sources concatenated | compressible |
| `records.json` | synthetic file-metadata JSON (Python, seed 5) | compressible |
