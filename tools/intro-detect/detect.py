#!/usr/bin/env python3
"""Prototype: find a short reference intro inside video files.

    detect.py INTRO_CLIP VIDEO [VIDEO ...]

Two steps, both done with ffmpeg and plain Python (no package to install):

1. Audio: ffmpeg computes a Chromaprint fingerprint (one 32-bit value every
   ~0.124 s) of the clip and of the beginning of each video. The clip is slid
   along the video; the position with the fewest differing bits wins.
2. Picture: around that position, small grayscale frames of both are compared
   to place the start to the nearest frame (skipped, with the audio time kept,
   when the pictures do not agree).

Read-only: no file is modified. Needs an ffmpeg built with the chromaprint
muxer (Jellyfin's own ffmpeg has it).
"""

import argparse
import json
import statistics
import subprocess
import sys
from array import array
from operator import xor

SAMPLE_RATE = 11025
# Chromaprint's default algorithm: 4096-sample frames moving by a third (1365
# samples; 1366 would drift by 0.2 s five minutes into a file).
HOP_SECONDS = (4096 // 3) / SAMPLE_RATE

# Share of differing bits above which the clip is considered absent. Unrelated
# audio sits near 0.5, the same audio re-encoded well below 0.15.
DEFAULT_MAX_ERROR = 0.25
# Below this many fingerprint values (~8 s of audio) a match is less trustworthy.
SHORT_CLIP_ITEMS = 44

FPS = 25
WIDTH, HEIGHT = 16, 9
REFINE_WINDOW = 1.0         # seconds searched on each side of the audio position
REFINE_MAX_DIFF = 18.0      # mean grey level difference (0-255) still "same picture"
REFINE_CONTRAST = 0.8       # best shift must beat the median shift by this factor
REFINE_MAX_FRAMES = 20 * FPS


class DetectError(Exception):
    pass


def run(ffmpeg, args):
    try:
        done = subprocess.run([ffmpeg, "-v", "error", "-nostdin", *args], capture_output=True, check=False)
    except OSError as ex:
        raise DetectError(f"cannot run {ffmpeg}: {ex}") from ex
    if done.returncode != 0:
        lines = done.stderr.decode(errors="replace").strip().splitlines()
        raise DetectError(lines[-1] if lines else f"ffmpeg exit code {done.returncode}")
    return done.stdout


def duration_of(ffmpeg, path):
    """Length in seconds, read from ffmpeg's banner (no ffprobe needed)."""
    done = subprocess.run([ffmpeg, "-hide_banner", "-nostdin", "-i", path], capture_output=True, check=False)
    for line in done.stderr.decode(errors="replace").splitlines():
        line = line.strip()
        if line.startswith("Duration:"):
            value = line.split()[1].rstrip(",")
            if value != "N/A":
                hours, minutes, seconds = value.split(":")
                return int(hours) * 3600 + int(minutes) * 60 + float(seconds)
    return None


def fingerprint(ffmpeg, path, seconds=None, audio_stream=0):
    limit = ["-t", str(seconds)] if seconds else []
    data = run(ffmpeg, [
        *limit, "-i", path, "-map", f"0:a:{audio_stream}",
        # first_pts=0 pads a late audio track, so positions stay video positions.
        "-af", "aresample=async=1:first_pts=0",
        "-ac", "1", "-ar", str(SAMPLE_RATE), "-f", "chromaprint", "-fp_format", "raw", "pipe:1",
    ])
    values = array("I")
    values.frombytes(data[: len(data) // 4 * 4])
    return values


def bit_errors(clip, video):
    """Share of differing bits for every position of the clip inside the video."""
    size = len(clip)
    total = 32 * size
    return [
        sum(map(int.bit_count, map(xor, clip, video[start:start + size]))) / total
        for start in range(len(video) - size + 1)
    ]


def frames(ffmpeg, path, start, seconds):
    data = run(ffmpeg, [
        "-ss", f"{start:.3f}", "-t", f"{seconds:.3f}", "-i", path, "-map", "0:v:0",
        "-vf", f"fps={FPS},scale={WIDTH}:{HEIGHT}:flags=area,format=gray",
        "-f", "rawvideo", "pipe:1",
    ])
    size = WIDTH * HEIGHT
    result = []
    for offset in range(0, len(data) - size + 1, size):
        frame = data[offset:offset + size]
        mean = sum(frame) // size
        # Removing the mean makes the comparison ignore a brightness change.
        result.append([pixel - mean for pixel in frame])
    return result


def refine_on_picture(ffmpeg, clip_path, video_path, audio_start, clip_frames):
    """Returns the start placed on the picture, or None when pictures disagree."""
    if not clip_frames:
        return None
    window_start = max(0.0, audio_start - REFINE_WINDOW)
    seconds = audio_start - window_start + REFINE_WINDOW + len(clip_frames) / FPS
    video_frames = frames(ffmpeg, video_path, window_start, seconds)
    shifts = min(int((audio_start - window_start + REFINE_WINDOW) * FPS) + 1, len(video_frames))
    scores = []
    for shift in range(shifts):
        pairs = list(zip(clip_frames, video_frames[shift:]))
        if len(pairs) < len(clip_frames) // 2:
            break
        diff = sum(sum(map(abs, map(int.__sub__, a, b))) for a, b in pairs)
        scores.append(diff / (len(pairs) * WIDTH * HEIGHT))
    if len(scores) < 3:
        return None
    best = min(range(len(scores)), key=scores.__getitem__)
    if scores[best] > REFINE_MAX_DIFF or scores[best] > REFINE_CONTRAST * statistics.median(scores):
        return None
    return window_start + best / FPS


class Clip:
    def __init__(self, ffmpeg, path, audio_stream=0, picture=True):
        self.path = path
        self.duration = duration_of(ffmpeg, path)
        self.fingerprint = fingerprint(ffmpeg, path, audio_stream=audio_stream)
        if self.duration is None:
            raise DetectError("cannot read the clip's length")
        if len(self.fingerprint) < 8:
            raise DetectError("the clip is too short to be fingerprinted (give at least 5 seconds)")
        if len(set(self.fingerprint)) < len(self.fingerprint) // 10 + 2:
            raise DetectError("the clip's audio is silent or constant: it would match any silence")
        self.frames = []
        if picture:
            try:
                self.frames = frames(ffmpeg, path, 0, self.duration)[:REFINE_MAX_FRAMES]
            except DetectError:
                pass  # audio-only clip: the audio position is used as it is

    @property
    def short(self):
        return len(self.fingerprint) < SHORT_CLIP_ITEMS


def detect(ffmpeg, clip, video_path, search_seconds, max_error=DEFAULT_MAX_ERROR, audio_stream=0):
    # The search window limits where the intro may START.
    limit = search_seconds + clip.duration if search_seconds else None
    video = fingerprint(ffmpeg, video_path, limit, audio_stream)
    if len(video) < len(clip.fingerprint):
        return {"file": video_path, "found": False, "error": "video shorter than the clip"}
    errors = bit_errors(clip.fingerprint, video)
    best = min(range(len(errors)), key=errors.__getitem__)
    away = len(clip.fingerprint) // 2
    others = errors[:max(0, best - away)] + errors[best + away + 1:]
    result = {
        "file": video_path,
        "found": errors[best] <= max_error,
        "bit_error": round(errors[best], 4),
        # Best score elsewhere in the file: the further from bit_error, the surer.
        "next_bit_error": round(min(others), 4) if others else None,
    }
    if not result["found"]:
        return result
    start = best * HOP_SECONDS
    refined = None
    if clip.frames:
        try:
            refined = refine_on_picture(ffmpeg, clip.path, video_path, start, clip.frames)
        except DetectError:
            refined = None
    if refined is not None:
        start = refined
    result.update(start=round(start, 3), end=round(start + clip.duration, 3),
                  placed_on="picture" if refined is not None else "audio")
    return result


def timecode(seconds):
    minutes, seconds = divmod(seconds, 60)
    hours, minutes = divmod(int(minutes), 60)
    return f"{hours:d}:{minutes:02d}:{seconds:06.3f}"


def main():
    parser = argparse.ArgumentParser(description="Find a short intro clip inside videos (read-only).")
    parser.add_argument("clip", help="video or audio file containing only the intro")
    parser.add_argument("videos", nargs="+", help="files to search")
    parser.add_argument("--search", type=float, default=10, metavar="MINUTES",
                        help="only look for an intro starting in the first MINUTES (0 = whole file, default 10)")
    parser.add_argument("--max-error", type=float, default=DEFAULT_MAX_ERROR,
                        help=f"share of differing bits accepted, 0-0.5 (default {DEFAULT_MAX_ERROR})")
    parser.add_argument("--audio-stream", type=int, default=0, help="audio track of the videos (0 = first)")
    parser.add_argument("--no-picture", action="store_true", help="skip the picture refinement")
    parser.add_argument("--ffmpeg", default="ffmpeg", help="path of an ffmpeg with the chromaprint muxer")
    parser.add_argument("--json", action="store_true", help="print the results as JSON")
    args = parser.parse_args()

    try:
        clip = Clip(args.ffmpeg, args.clip, picture=not args.no_picture)
    except DetectError as ex:
        print(f"Intro clip: {ex}", file=sys.stderr)
        return 2
    if clip.short:
        print("Warning: the clip is shorter than ~8 s, false matches are more likely.", file=sys.stderr)

    results = []
    for path in args.videos:
        try:
            result = detect(args.ffmpeg, clip, path, args.search * 60, args.max_error, args.audio_stream)
        except DetectError as ex:
            result = {"file": path, "found": False, "error": str(ex)}
        results.append(result)
        if args.json:
            continue
        if result.get("error"):
            print(f"ERROR      {path}: {result['error']}")
        elif result["found"]:
            print(f"FOUND      {timecode(result['start'])} -> {timecode(result['end'])}  "
                  f"(bit error {result['bit_error']:.1%}, placed on {result['placed_on']})  {path}")
        else:
            print(f"not found  (best bit error {result['bit_error']:.1%})  {path}")
    if args.json:
        print(json.dumps(results, indent=2))
    return 0 if all("error" not in r for r in results) else 1


if __name__ == "__main__":
    sys.exit(main())
