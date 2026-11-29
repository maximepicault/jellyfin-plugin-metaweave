#!/usr/bin/env python3
"""Adds (or removes) the generated series used by intro-ui-real.mjs.

    intro-media.py <host_media_dir> [--remove]

Series "Intro Test": the intro of season 1 starts at 0 s (E01), 37.32 s (E02) and
20 s (E04, whose AC-3 sound a browser cannot play); E03 has none; season 2 has
another intro at 15 s. Series "Intro Test Bis" shares a 4 s logo: at 0 s (E01)
and 12 s (E02). Also writes <media_dir>/../intro-clip-b.mkv, the clip of
season 2, outside the library. Needs ffmpeg on the host.
"""

import shutil
import subprocess
import sys
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
from intro_gen import Segment, encode  # noqa: E402

if len(sys.argv) < 2:
    sys.exit(__doc__)
media = Path(sys.argv[1])
series = media / "series" / "Intro Test"
bis = media / "series" / "Intro Test Bis"
upload = media.parent / "intro-clip-b.mkv"

if "--remove" in sys.argv:
    shutil.rmtree(series, ignore_errors=True)
    shutil.rmtree(bis, ignore_errors=True)
    upload.unlink(missing_ok=True)
    sys.exit(0)

intro_a, intro_b, body = Segment(1, 24.0), Segment(3, 20.0), Segment(10, 60.0)


def cold(seconds):
    return Segment(int(seconds * 100), seconds)


for season in (1, 2):
    (series / f"Season {season:02d}").mkdir(parents=True, exist_ok=True)
for season, number, parts, options in (
        (1, 1, [intro_a, body], {}),
        (1, 2, [cold(37.32), intro_a, body], {}),
        (1, 3, [cold(45.0), body], {}),
        (1, 4, [cold(20.0), intro_a, body], {"audio_args": ("-c:a", "ac3", "-b:a", "128k")}),
        (2, 1, [cold(15.0), intro_b, body], {})):
    encode("ffmpeg", series / f"Season {season:02d}", f"Intro Test S{season:02d}E{number:02d}", parts, **options)
encode("ffmpeg", media.parent, upload.stem, [intro_b])
logo = Segment(5, 4.0)
(bis / "Season 01").mkdir(parents=True, exist_ok=True)
encode("ffmpeg", bis / "Season 01", "Intro Test Bis S01E01", [logo, body])
encode("ffmpeg", bis / "Season 01", "Intro Test Bis S01E02", [cold(12.0), logo, body])
subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", "gradients=s=400x600:c0=0x1d5566:c1=0x4b2a55:d=1",
                "-frames:v", "1", str(series / "poster.jpg")], check=True)
subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", "gradients=s=400x600:c0=0x7a4a24:c1=0x1d1730:d=1",
                "-frames:v", "1", str(bis / "poster.jpg")], check=True)
print(series)
