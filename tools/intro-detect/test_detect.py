#!/usr/bin/env python3
"""Checks detect.py on generated videos whose intro position is known.

    test_detect.py [--ffmpeg PATH]

Everything is synthetic (random melodies, random block pictures) and written to
a temporary folder removed at the end. About a minute.
"""

import argparse
import math
import random
import subprocess
import sys
import tempfile
import time
import wave
from array import array
from pathlib import Path

sys.dont_write_bytecode = True  # keep the repository free of __pycache__

import detect  # noqa: E402

RATE = 22050
FPS = detect.FPS
SAMPLES_PER_FRAME = RATE // FPS
W, H = 64, 36


def melody(seed, frames, amplitude=6000):
    rng = random.Random(seed)
    wanted = frames * SAMPLES_PER_FRAME
    out = array("h")
    while len(out) < wanted:
        steps = [2 * math.pi * 220 * 2 ** (rng.randrange(36) / 12) / RATE for _ in range(3)]
        length = int(rng.uniform(0.15, 0.6) * RATE)
        a, b, c = steps
        level = amplitude / 3
        sin = math.sin
        out.extend(int(level * (sin(a * i) + sin(b * i) + sin(c * i))) for i in range(length))
    return out[:wanted]


def pictures(seed, frames):
    """Shots of 0.5 to 2 s made of random grey blocks, with a bar moving across."""
    rng = random.Random(seed)
    out = []
    while len(out) < frames:
        grid = [[rng.randrange(20, 220) for _ in range(8)] for _ in range(6)]
        base = bytes(grid[y * 6 // H][x * 8 // W] for y in range(H) for x in range(W))
        column = rng.randrange(W)
        for step in range(int(rng.uniform(0.5, 2.0) * FPS)):
            frame = bytearray(base)
            x = (column + step) % (W - 4)
            for y in range(H):
                frame[y * W + x: y * W + x + 4] = b"\xff\xff\xff\xff"
            out.append(bytes(frame))
    return out[:frames]


class Segment:
    def __init__(self, seed, seconds, audio_seed=None):
        self.frames = round(seconds * FPS)
        self.audio = melody(seed if audio_seed is None else audio_seed, self.frames)
        self.video = pictures(seed, self.frames)


def encode(ffmpeg, folder, name, segments, *, size="640x360", video_args=(), audio_args=("-c:a", "aac", "-b:a", "128k"),
           noise=None, audio_delay=0.0, picture_filter=""):
    audio, video = array("h"), []
    for index, segment in enumerate(segments):
        samples = segment.audio
        if noise and index in noise:
            # "Voice-over": another melody mixed over this segment, noise[index] dB below it.
            over = melody(9000 + index, segment.frames, int(6000 * 10 ** (-noise[index] / 20)))
            samples = array("h", map(int.__add__, samples, over))
        audio.extend(samples)
        video.extend(segment.video)
    wav = folder / f"{name}.wav"
    raw = folder / f"{name}.raw"
    with wave.open(str(wav), "wb") as out:
        out.setnchannels(1)
        out.setsampwidth(2)
        out.setframerate(RATE)
        out.writeframes(audio[int(audio_delay * RATE):].tobytes())
    raw.write_bytes(b"".join(video))
    target = folder / f"{name}.mkv"
    subprocess.run([
        ffmpeg, "-v", "error", "-nostdin", "-y",
        "-f", "rawvideo", "-pix_fmt", "gray", "-s", f"{W}x{H}", "-r", str(FPS), "-i", str(raw),
        "-itsoffset", str(audio_delay), "-i", str(wav),
        "-map", "0:v", "-map", "1:a",
        "-vf", f"{picture_filter}scale={size}:flags=neighbor,format=yuv420p", "-c:v", "libx264", "-preset", "veryfast", *video_args,
        *audio_args, str(target),
    ], check=True)
    wav.unlink()
    raw.unlink()
    return str(target)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--ffmpeg", default="ffmpeg")
    ffmpeg = parser.parse_args().ffmpeg
    failures = 0

    with tempfile.TemporaryDirectory(prefix="intro-detect-") as tmp:
        folder = Path(tmp)
        intro = Segment(1, 24.0)
        short_intro = Segment(2, 6.0)
        body = Segment(10, 70.0)

        def cold(seconds):
            return Segment(int(seconds * 100), seconds)

        low = ("-c:a", "libopus", "-b:a", "48k")
        # name, intro start (None = must not be found), encode() arguments, segments
        cases = [
            ("intro at the start", 0.0, {}, [intro, body]),
            ("after a cold open", 37.32, {}, [cold(37.32), intro, body]),
            ("low resolution, Opus 48k, 23.976 fps", 61.52,
             {"size": "256x144", "audio_args": low, "video_args": ("-crf", "36", "-r", "24000/1001")},
             [cold(61.52), intro, body]),
            ("quieter, muffled, brighter picture", 12.8,
             {"audio_args": ("-c:a", "aac", "-b:a", "96k", "-af", "volume=-15dB,lowpass=f=3000"),
              "picture_filter": "lutyuv=y=val+30,"},
             [cold(12.8), intro, body]),
            ("audio track starting 1.5 s late", 20.0, {"audio_delay": 1.5}, [cold(20.0), intro, body]),
            ("voice-over 10 dB below", 28.4, {"noise": {1: 10}}, [cold(28.4), intro, body]),
            ("voice-over 3 dB below", 28.4, {"noise": {1: 3}}, [cold(28.4), intro, body]),
            ("no intro", None, {}, [cold(45.0), body]),
            ("same picture, other soundtrack", None, {}, [cold(15.0), Segment(1, 24.0, audio_seed=555), body]),
        ]

        reference = encode(ffmpeg, folder, "reference", [intro], size="480x270", audio_args=low)
        short_reference = encode(ffmpeg, folder, "short", [short_intro])
        clip = detect.Clip(ffmpeg, reference)
        short_clip = detect.Clip(ffmpeg, short_reference)
        cases_with_clip = [(*case, clip) for case in cases] + [
            ("6 s intro", 33.0, {}, [cold(33.0), short_intro, body], short_clip),
            ("6 s intro, absent", None, {}, [cold(45.0), body], short_clip),
        ]

        print(f"{'case':40} {'expected':>9} {'found':>9} {'error':>8} {'bits':>6} {'next':>6}  placed on")
        for number, (name, expected, options, segments, used) in enumerate(cases_with_clip):
            video = encode(ffmpeg, folder, f"case{number}", segments, **options)
            started = time.monotonic()
            result = detect.detect(ffmpeg, used, video, 600)
            elapsed = time.monotonic() - started
            if expected is None:
                ok = not result["found"]
            else:
                # Picture placement is to the frame; the audio alone to one fingerprint step.
                tolerance = 0.06 if result.get("placed_on") == "picture" else 0.2
                ok = result["found"] and abs(result["start"] - expected) <= tolerance
            failures += not ok
            found = f"{result['start']:.3f}" if result["found"] else "-"
            gap = f"{(result['start'] - expected) * 1000:+.0f} ms" if result["found"] and expected is not None else "-"
            wanted = "absent" if expected is None else f"{expected:.3f}"
            print(f"{name:40} {wanted:>9} {found:>9} {gap:>8} {result['bit_error']:6.1%} "
                  f"{result['next_bit_error']:6.1%}  {result.get('placed_on', '-'):8} "
                  f"{elapsed:4.1f}s  {'ok' if ok else 'FAIL'}")

        print("\nAudio alone (no picture refinement):")
        audio_only = detect.Clip(ffmpeg, reference, picture=False)
        for number, (name, expected, _, _, used) in enumerate(cases_with_clip):
            if expected is None or used is not clip:
                continue
            result = detect.detect(ffmpeg, audio_only, str(folder / f"case{number}.mkv"), 600)
            if result["found"]:
                print(f"  {name:40} {(result['start'] - expected) * 1000:+5.0f} ms")
            else:
                print(f"  {name:40} not found")

    print(f"\n{len(cases_with_clip) - failures}/{len(cases_with_clip)} cases ok")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
