"""Generated test videos whose intro position is known: random melodies and random block pictures.

Used by intro-real.py and intro-media.py. Needs ffmpeg on the host.
"""

import math
import random
import subprocess
import wave
from array import array

RATE = 22050
FPS = 25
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
