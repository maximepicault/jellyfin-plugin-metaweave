#!/usr/bin/env python3
"""End-to-end test of cutting a passage out of episode files, against the test Jellyfin.

    intro-cut-real.py <url> <host_media_dir>

Adds a series of generated videos (two sound tracks, embedded and external
subtitles, chapters; MKV and MP4), cuts them through the REST API with both
methods and compares the files on disk with their originals: frames, sound,
subtitles, chapters, restoring and validating. Removes what it added.
Needs ffmpeg on the host.
"""

import hashlib
import json
import math
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import wave
from array import array
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
from intro_gen import RATE, Segment, encode, melody  # noqa: E402

if len(sys.argv) != 3:
    sys.exit(__doc__)
URL, MEDIA = sys.argv[1].rstrip("/"), Path(sys.argv[2])
CLIENT = 'MediaBrowser Client="ui-test", Device="cut", DeviceId="cm-cut-test", Version="1.0"'
TICKS = 10_000_000
BACKUP = ".intro-original"
checks = failures = 0


def check(label, ok, detail=""):
    global checks, failures
    checks += 1
    failures += not ok
    print(f"  {'ok  ' if ok else 'FAIL'} {label}" + ("" if ok or detail == "" else f"  -> {detail}"))


def call(method, path, body=None, token=None, raw=None):
    headers = {"Authorization": f'MediaBrowser Token="{token}"' if token else CLIENT}
    data = raw
    if body is not None:
        data, headers["Content-Type"] = json.dumps(body).encode(), "application/json"
    elif raw is not None:
        headers["Content-Type"] = "application/octet-stream"
    request = urllib.request.Request(URL + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=180) as response:
            status, text = response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        status, text = error.code, error.read().decode(errors="replace")
    try:
        return status, json.loads(text) if text else None
    except json.JSONDecodeError:
        return status, text


def login(name, password):
    status, body = call("POST", "/Users/AuthenticateByName", {"Username": name, "Pw": password})
    if status != 200:
        sys.exit(f"login of {name} failed: {status}")
    return body["AccessToken"]


def wait(what, probe, seconds=300):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        value = probe()
        if value:
            return value
        time.sleep(0.5)
    sys.exit(f"timeout: {what}")


admin = login("admin", "admin")


def items(kind):
    return call("GET", f"/Items?IncludeItemTypes={kind}&Recursive=true&Fields=Path", token=admin)[1]["Items"]


def episodes():
    return {Path(i["Path"]).name: i for i in items("Episode")
            if "/series/Intro Cut Test/" in i.get("Path", "") and i.get("RunTimeTicks")}


def tasks_idle():
    return all(t["State"] == "Idle" for t in call("GET", "/ScheduledTasks", token=admin)[1])


def runtime(item):
    return call("GET", f"/Items?Ids={item['Id']}", token=admin)[1]["Items"][0]["RunTimeTicks"] / TICKS


def segments(item):
    body = call("GET", f"/MediaSegments/{item['Id']}?includeSegmentTypes=Intro", token=admin)[1]
    return [(round(s["StartTicks"] / TICKS, 2), round(s["EndTicks"] / TICKS, 2)) for s in body["Items"]]


def cuts():
    return call("GET", "/CustomMetadata/Intros/FileCut", token=admin)[1]


def plan(item, start, end, token=None):
    query = urllib.parse.urlencode({"episodeId": item["Id"], "start": start, "end": end})
    return call("GET", f"/CustomMetadata/Intros/FileCut/Plan?{query}", token=token or admin)


def cut(item, start, end, mode, token=None):
    """(status, the cut being made right after the request, or the refusal)"""
    status, body = call("POST", "/CustomMetadata/Intros/FileCut", {"EpisodeId": item["Id"], "Start": start, "End": end, "Mode": mode}, token=token or admin)
    return status, body["Job"] if isinstance(body, dict) else body


def finished():
    """The last cut's outcome once nothing is being made or waiting"""
    state = cuts()
    job = state["Job"]
    return job if job and job["State"] != "running" and not state["Queue"] else None


def pending(item):
    return next((c for c in cuts()["Pending"] if c["EpisodeId"] == item["Id"]), None)


def act(record, what):
    return call("POST", f"/CustomMetadata/Intros/FileCut/{record['Id']}/{what}", token=admin)


# ---------- What is in a file ----------
def probe(path):
    out = subprocess.run(["ffprobe", "-v", "error", "-print_format", "json", "-show_format", "-show_streams", "-show_chapters", str(path)],
                         capture_output=True, check=True).stdout
    return json.loads(out)


def duration(path):
    return float(probe(path)["format"]["duration"])


def streams(path):
    return [(s["codec_type"], s.get("tags", {}).get("language")) for s in probe(path)["streams"]]


def chapters(path):
    return [(round(float(c["start_time"]), 1), round(float(c["end_time"]), 1), c.get("tags", {}).get("title")) for c in probe(path).get("chapters", [])]


def cues(path, stream="0:s:0"):
    source = ["-i", str(path)] + ([] if path.suffix == ".srt" else ["-map", stream])
    text = subprocess.run(["ffmpeg", "-v", "error", *source, "-f", "srt", "-"], capture_output=True, check=True).stdout.decode()
    result = []
    for block in text.replace("\r", "").strip().split("\n\n"):
        lines = block.split("\n")
        if len(lines) > 2 and "-->" in lines[1]:
            start, end = (sum(float(p) * m for p, m in zip(t.strip().replace(",", ".").split(":"), (3600, 60, 1))) for t in lines[1].split("-->"))
            result.append((round(start, 1), round(end, 1), lines[2]))
    return result


def picture(path, at):
    """The grey pixels of the frame shown at `at` seconds"""
    return subprocess.run(["ffmpeg", "-v", "error", "-ss", f"{at:.3f}", "-i", str(path), "-map", "0:v:0", "-frames:v", "1",
                           "-pix_fmt", "gray", "-f", "rawvideo", "-"], capture_output=True, check=True).stdout


def frame_match(a, at, b, bt):
    """PSNR in dB between the frame of a at `at` and the frame of b at `bt` (inf = identical, 0 = no frame)"""
    first, other = picture(a, at), picture(b, bt)
    if not first or len(first) != len(other):
        return 0.0
    error = sum((x - y) ** 2 for x, y in zip(first, other)) / len(first)
    return math.inf if error == 0 else 10 * math.log10(255 ** 2 / error)


def near_match(a, at, b, bt):
    """The same within one frame (25 per second): an encoded cut asked between two frames keeps the next one"""
    return max(frame_match(a, at, b, bt + step) for step in (0.0, -0.04, 0.04))


def sound(path, start, seconds, track=0):
    raw = subprocess.run(["ffmpeg", "-v", "error", "-ss", f"{start:.3f}", "-t", f"{seconds:.3f}", "-i", str(path), "-map", f"0:a:{track}",
                          "-ac", "1", "-ar", "8000", "-f", "s16le", "-"], capture_output=True, check=True).stdout
    out = array("h")
    out.frombytes(raw)
    return out


def sound_offset(new, at, old, old_at, track=0):
    """(offset in ms, correlation) of the second of sound at `at` in the new file against `old_at` in the old one"""
    a = sound(new, at, 1.0, track)
    b = sound(old, old_at - 0.1, 1.2, track)
    norm = math.sqrt(sum(x * x for x in a)) or 1
    best = (0, -1.0)
    for lag in range(0, len(b) - len(a) + 1):
        part = b[lag:lag + len(a)]
        score = sum(map(int.__mul__, a, part)) / (norm * (math.sqrt(sum(x * x for x in part)) or 1))
        if score > best[1]:
            best = (lag, score)
    return (best[0] / 8 - 100, best[1])


def errors(path):
    return subprocess.run(["ffmpeg", "-v", "error", "-i", str(path), "-map", "0:V", "-map", "0:a", "-f", "null", "-"], capture_output=True).stderr.decode().strip()


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


# ---------- The test files ----------
CUES = [(2, 4, "avant"), (12, 13, "dedans"), (25, 27, "apres un"), (50, 52, "apres deux")]


def stamp(t):
    return f"{int(t // 3600):02d}:{int(t % 3600 // 60):02d}:{int(t % 60):02d},{round(t % 1 * 1000):03d}"


series_dir = MEDIA / "series" / "Intro Cut Test"
season = series_dir / "Season 01"
user_id = None
intro_id = None
with tempfile.TemporaryDirectory(prefix="intro-cut-") as tmp:
    work = Path(tmp)
    try:
        print("Test videos")
        season.mkdir(parents=True, exist_ok=True)
        opening, content, logo_part = Segment(1, 24.0), Segment(10, 40.0), Segment(2, 37.32)
        base = Path(encode("ffmpeg", work, "base", [logo_part, opening, content], video_args=("-g", "50", "-sc_threshold", "0", "-bf", "3")))
        subs = work / "subs.srt"
        subs.write_text("".join(f"{n}\n{stamp(a)} --> {stamp(b)}\n{text}\n\n" for n, (a, b, text) in enumerate(CUES, 1)))
        total = duration(base)
        meta = work / "chapters.txt"
        marks = [(0, 10, "Un"), (10, 17, "Dedans"), (17, 60, "Deux"), (60, total, "Trois")]
        meta.write_text(";FFMETADATA1\n" + "".join(f"[CHAPTER]\nTIMEBASE=1/1000\nSTART={int(a * 1000)}\nEND={int(b * 1000)}\ntitle={t}\n" for a, b, t in marks))
        second = work / "second.wav"
        with wave.open(str(second), "wb") as out:
            out.setnchannels(1)
            out.setsampwidth(2)
            out.setframerate(RATE)
            out.writeframes(melody(77, int(total * 25) + 1).tobytes())

        def build(name, extra=()):
            target = season / name
            mp4 = target.suffix == ".mp4"
            subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(base), "-i", str(second), "-i", str(subs), "-i", str(meta),
                            "-map", "0:v", "-map", "0:a", "-map", "1:a", "-map", "2", "-map_chapters", "3", "-c:v", "copy", "-c:a:0", "copy",
                            "-c:a:1", "aac", "-c:s", "mov_text" if mp4 else "srt", "-metadata:s:a:0", "language=eng",
                            "-metadata:s:a:1", "language=fre", "-metadata:s:s:0", "language=fre", "-t", f"{total:.3f}", *extra, str(target)], check=True)
            return target

        f1 = build("Intro Cut Test S01E01.mkv")
        f2 = build("Intro Cut Test S01E02.mkv")
        f3 = build("Intro Cut Test S01E03.mp4")
        # The same pictures declared HDR
        f4 = build("Intro Cut Test S01E04.mkv", ("-bsf:v", "h264_metadata=colour_primaries=9:transfer_characteristics=16:matrix_coefficients=9"))
        side = season / "Intro Cut Test S01E02.fr.srt"
        shutil.copy(subs, side)
        originals = work / "originals"
        originals.mkdir()
        for f in (f1, f2, f3, f4, side):
            shutil.copy(f, originals / f.name)
        o1, o2, o3 = (originals / f.name for f in (f1, f2, f3))

        call("POST", "/Library/Refresh", token=admin)
        time.sleep(3)
        found = wait("the test episodes", lambda: (e := episodes()) and len(e) == 4 and e, 240)
        wait("library scan", tasks_idle)
        e1, e2, e3, e4 = (found[f.name] for f in (f1, f2, f3, f4))
        series = next(s for s in items("Series") if s.get("Path", "").endswith("/Intro Cut Test"))["Id"]
        clip = Path(encode("ffmpeg", work, "clip", [opening]))
        status, info = call("POST", f"/CustomMetadata/Intros?name=Opening&target={series}", token=admin, raw=clip.read_bytes())
        intro_id = info["Id"]
        call("POST", f"/CustomMetadata/Intros/{intro_id}/Analyze", token=admin)
        wait("analysis", lambda: not call("GET", "/CustomMetadata/Intros/Status", token=admin)[1]["Running"])
        check("the opening is found before any cut", len(segments(e2)) == 1 and abs(segments(e2)[0][0] - 37.32) < 0.1, segments(e2))

        print("Access and refusals")
        check("no token: 401", call("GET", "/CustomMetadata/Intros/FileCut")[0] == 401)
        _, user = call("POST", "/Users/New", {"Name": "cut-test-user", "Password": "cut-test-user"}, token=admin)
        user_id = user["Id"]
        plain = login("cut-test-user", "cut-test-user")
        check("simple user: 403 on the plan and the cut", plan(e2, 10, 17, plain)[0] == 403 and cut(e2, 10, 17, "fast", plain)[0] == 403)
        for label, start, end, words in (("end before start", 20, 10, "la fin après le début"), ("after the end", 10, 500, "dans la vidéo"),
                                         ("less than a second", 10, 10.5, "au moins 1 seconde"), ("almost everything", 1, total - 1, "au moins 10 secondes")):
            status, message = plan(e2, start, end)
            check(f"{label}: 400", status == 400 and words in str(message), (status, message))
        status, message = cut(e2, 10.3, 17.2, "magic")
        check("unknown method: 400", status == 400, (status, message))
        os.chmod(season, 0o555)
        status, message = plan(e2, 10.3, 17.2)
        os.chmod(season, 0o755)
        check("folder not writable: refused with the reason", status == 400 and "droit d'écrire" in str(message), (status, message))

        print("Plan")
        status, p = plan(e2, 10.3, 17.2)
        check("precise removes exactly what is asked", status == 200 and p["Precise"]["Possible"] and p["Precise"]["Start"] == 10.3 and p["Precise"]["End"] == 17.2, p)
        check("fast removes from keyframe to keyframe, inside the passage",
              p["Fast"]["Possible"] and abs(p["Fast"]["Start"] - 12) < 0.05 and abs(p["Fast"]["End"] - 16) < 0.05, p["Fast"])
        status, p = plan(e2, 12.2, 13.8)
        check("no two keyframes inside: only precise", not p["Fast"]["Possible"] and "images clés" in p["Fast"]["Reason"] and p["Precise"]["Possible"], p)
        status, p = plan(e4, 10.3, 17.2)
        check("HDR: only fast", not p["Precise"]["Possible"] and "HDR" in p["Precise"]["Reason"] and p["Fast"]["Possible"], p)
        status, message = cut(e4, 10.3, 17.2, "precise")
        check("HDR precise cut refused", status == 400 and "HDR" in str(message), (status, message))
        check("planning changes nothing", all(digest(f) == digest(originals / f.name) for f in (f1, f2, f3, f4)))

        print("Precise cut (MKV with an external subtitle)")
        status, job = cut(e2, 10.3, 17.2, "precise")
        check("cut starts", status == 200 and job["State"] == "running", (status, job))
        job = wait("cut", finished)
        check("cut done", job["State"] == "done", job)
        removed = 6.9
        backup = Path(str(f2) + BACKUP)
        check("the original is kept, untouched", backup.exists() and digest(backup) == digest(o2))
        check("no work file left", not list(season.glob("*.intro-cut")) and not list(season.glob("*.intro-probe")))
        check("length: the original less the passage", abs(duration(f2) - (duration(o2) - removed)) < 0.2, (duration(f2), duration(o2)))
        check("same streams and languages", streams(f2) == streams(o2), (streams(f2), streams(o2)))
        check("decodes without error", errors(f2) == "", errors(f2)[:200])
        before, junction, after = frame_match(f2, 5, o2, 5), near_match(f2, 10.4, o2, 10.4 + removed), near_match(f2, 40, o2, 40 + removed)
        check("pictures: before, at the junction and after are the original's, to a frame", min(before, junction, after) > 30, (before, junction, after))
        for track in (0, 1):
            for label, at, old in (("before", 6.0, 6.0), ("after", 30.0, 30.0 + removed)):
                lag, score = sound_offset(f2, at, o2, old, track)
                check(f"sound track {track + 1} {label}: in step (within 40 ms)", abs(lag) <= 40 and score > 0.9, (lag, round(score, 3)))
        expected = [(2.0, 4.0, "avant"), (18.1, 20.1, "apres un"), (43.1, 45.1, "apres deux")]
        check("embedded subtitles moved, the cue inside gone", cues(f2) == expected, cues(f2))
        check("external subtitles moved", cues(side) == expected, cues(side))
        check("their original kept", Path(str(side) + BACKUP).read_text() == (originals / side.name).read_text())
        got = chapters(f2)
        check("chapters moved", [(a, t) for a, _, t in got] == [(0.0, "Un"), (10.0, "Dedans"), (10.3, "Deux"), (53.1, "Trois")]
              or [(a, t) for a, _, t in got] == [(0.0, "Un"), (10.3, "Deux"), (53.1, "Trois")], got)
        wait("Jellyfin's new length", lambda: abs(runtime(e2) - duration(f2)) < 0.5, 60)
        check("same item, new length in Jellyfin, the original not listed as a video",
              episodes()[f2.name]["Id"] == e2["Id"] and len([i for i in items("Episode") if "/Intro Cut Test/" in i.get("Path", "")]) == 4)
        segs = wait("the segment after the cut", lambda: (s := segments(e2)) and abs(s[0][0] - (37.32 - removed)) < 0.15 and s, 60)
        check("the opening is found again at its new place", len(segs) == 1, segs)
        record = pending(e2)
        check("listed as waiting", record and record["Mode"] == "precise" and record["Start"] == 10.3 and record["OriginalSize"] == o2.stat().st_size, record)
        status, message = cut(e2, 1, 8, "fast")
        check("no second cut while one waits", status == 400 and "attend déjà" in str(message), (status, message))

        print("Restoring")
        status, message = act(record, "Restore")
        check("restore accepted", status == 200, (status, message))
        check("the file is the original again, byte for byte", digest(f2) == digest(o2))
        check("the external subtitle too", side.read_bytes() == (originals / side.name).read_bytes())
        check("nothing left beside", not list(season.glob("*" + BACKUP)) and not pending(e2))
        wait("Jellyfin's length back", lambda: abs(runtime(e2) - duration(o2)) < 0.5, 60)
        check("the segment is back", wait("segment", lambda: (s := segments(e2)) and abs(s[0][0] - 37.32) < 0.15 and s, 60) is not None)
        check("restoring again: 400", act(record, "Restore")[0] == 400)

        print("Fast cut, then validation")
        status, job = cut(e1, 10.3, 17.2, "fast")
        job = wait("cut", finished)
        check("fast cut done", status == 200 and job["State"] == "done", job)
        check("length less 4 s", abs(duration(f1) - (duration(o1) - 4)) < 0.2, (duration(f1), duration(o1)))
        same = [frame_match(f1, 11.8, o1, 11.8), frame_match(f1, 12.0, o1, 16.0), frame_match(f1, 12.4, o1, 16.4), frame_match(f1, 60, o1, 64)]
        check("pictures identical to the original's (copied)", all(v == math.inf for v in same), same)
        check("decodes without error", errors(f1) == "", errors(f1)[:200])
        lag, score = sound_offset(f1, 30.0, o1, 34.0)
        check("sound in step after the junction", abs(lag) <= 60 and score > 0.9, (lag, round(score, 3)))
        check("same streams", streams(f1) == streams(o1), streams(f1))
        check("subtitles moved", cues(f1) == [(2.0, 4.0, "avant"), (21.0, 23.0, "apres un"), (46.0, 48.0, "apres deux")], cues(f1))
        record = pending(e1)
        status, message = act(record, "Validate")
        check("validated: the original is deleted", status == 200 and not Path(str(f1) + BACKUP).exists() and not pending(e1), (status, message))
        check("validating again: 400", act(record, "Validate")[0] == 400)
        shortened = digest(f1)
        status, job = cut(e1, 0, 8.2, "fast")
        job = wait("cut", finished)
        check("a validated file can be cut again, from its start", job["State"] == "done" and abs(duration(f1) - (duration(o1) - 4 - 8)) < 0.2, (job, duration(f1)))
        match = frame_match(f1, 0.0, o1, 8.0)
        check("it now begins on the keyframe at 8 s", match == math.inf, match)
        act(pending(e1), "Restore")
        check("restoring that one keeps the validated cut", digest(f1) == shortened)

        print("Precise cut of the start (MP4)")
        status, job = cut(e3, 0, 12.5, "precise")
        job = wait("cut", finished)
        check("done", status == 200 and job["State"] == "done", job)
        check("length", abs(duration(f3) - (duration(o3) - 12.5)) < 0.2, (duration(f3), duration(o3)))
        first, later = near_match(f3, 0, o3, 12.5), near_match(f3, 30, o3, 42.5)
        check("starts on the asked picture, to a frame", first > 30 and later > 30, (first, later))
        check("MP4 subtitles moved", [c[2] for c in cues(f3)] == ["dedans", "apres un", "apres deux"] and cues(f3)[1][0] == 12.5, cues(f3))
        check("two sound tracks with their languages", [s for s in streams(f3) if s[0] == "audio"] == [("audio", "eng"), ("audio", "fre")], streams(f3))
        lag, score = sound_offset(f3, 20.0, o3, 32.5)
        check("sound in step", abs(lag) <= 40 and score > 0.9, (lag, round(score, 3)))

        print("A replaced file is not overwritten")
        record = pending(e3)
        check("an untouched cut is not flagged", record["Changed"] is False, record)
        kept = Path(str(f3) + BACKUP)
        shutil.copy(o3, f3)
        check("a replaced video is flagged in the list", pending(e3)["Changed"] is True, pending(e3))
        status, message = act(record, "Restore")
        check("restore refused when the video was replaced", status == 400 and "remplacée" in str(message), (status, message))
        check("both files still there", f3.exists() and kept.exists())
        check("validating then deletes only the kept original", act(record, "Validate")[0] == 200 and not kept.exists() and digest(f3) == digest(o3))

        print("A cut whose folder disappeared")
        status, job = cut(e1, 20.3, 27.2, "fast")
        wait("cut", finished)
        record = pending(e1)
        away = series_dir.parent / "intro-cut-moved"
        season.rename(away)
        gone = pending(e1)
        status, message = act(record, "Validate")
        check("flagged, and kept while Jellyfin still has the episode",
              gone["Changed"] is True and status == 400 and "disque débranché" in str(message) and pending(e1), (gone, status, message))
        call("POST", "/Library/Refresh", token=admin)
        wait("the episodes to leave the library", lambda: tasks_idle() and not episodes(), 180)
        status, message = act(record, "Validate")
        check("once Jellyfin has removed it, the entry can be closed", status == 200 and not cuts()["Pending"], (status, message))
        away.rename(season)
        check("the files were not touched", Path(str(f1) + BACKUP).exists() and f1.exists())
        Path(str(f1) + BACKUP).unlink()
        shutil.copy(o1, f1)
        call("POST", "/Library/Refresh", token=admin)
        found = wait("the episodes back", lambda: tasks_idle() and (e := episodes()) and len(e) == 4 and e, 180)
        e2 = found[f2.name]

        print("Files found on the disk")

        def found_files():
            return call("GET", "/CustomMetadata/Intros/FileCut/Files", token=admin)[1]

        def resolve(item, what):
            status, message = call("POST", f"/CustomMetadata/Intros/FileCut/Files/{item['Id']}/{what}", token=admin)
            return status, message

        check("simple user: 403", call("GET", "/CustomMetadata/Intros/FileCut/Files", token=plain)[0] == 403)
        for record in cuts()["Pending"]:
            act(record, "Restore")
        check("nothing found on a clean disk", found_files() == [], found_files())
        status, job = cut(e1, 20.3, 27.2, "fast")
        wait("cut", finished)
        check("a waiting cut's original is not listed", found_files() == [], found_files())
        act(pending(e1), "Restore")

        # A cut nobody tracks any more: a shorter video, its original and its subtitle's original beside it
        orphan, side_backup, working = Path(str(f2) + BACKUP), Path(str(side) + BACKUP), Path(str(f1) + ".intro-cut")
        shutil.copy(o2, orphan)
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(o2), "-t", "60", "-map", "0", "-c", "copy", str(f2)], check=True)
        shutil.copy(originals / side.name, side_backup)
        side.write_text("1\n00:00:01,000 --> 00:00:02,000\nautre\n")
        working.write_bytes(b"x" * 1000)
        listed = {i["File"]: i for i in found_files()}
        check("found: the original and the work file", sorted(listed) == sorted([orphan.name, working.name]), listed)
        item = listed.get(orphan.name, {})
        check("the original tells its length and the video's, and takes its subtitle",
              item.get("Kind") == "video" and item.get("TargetExists") and abs(item["OriginalDuration"] - duration(o2)) < 0.2
              and abs(item["VideoDuration"] - 60) < 2.5 and item["Subtitles"] == [side_backup.name] and item["EpisodeId"] == e2["Id"], item)
        check("the search changes nothing", orphan.exists() and working.exists() and side_backup.exists())
        status, message = cut(e2, 5, 12, "fast")
        check("no new cut while an original is there, with where to look", status == 400 and "Fichiers coupés" in str(message), (status, message))
        check("simple user cannot act: 403", call("POST", f"/CustomMetadata/Intros/FileCut/Files/{item['Id']}/Delete", token=plain)[0] == 403)
        check("unknown file: 400", resolve({"Id": "0" * 32}, "Delete")[0] == 400)
        check("a work file cannot be restored", resolve(listed[working.name], "Restore")[0] == 400 and working.exists())
        status, message = resolve(item, "Restore")
        check("original restored, with its subtitle",
              status == 200 and digest(f2) == digest(o2) and side.read_bytes() == (originals / side.name).read_bytes()
              and not orphan.exists() and not side_backup.exists(), (status, message))
        wait("Jellyfin's length back", lambda: abs(runtime(e2) - duration(o2)) < 0.5, 60)
        status, message = resolve(listed[working.name], "Delete")
        check("work file deleted", status == 200 and not working.exists() and found_files() == [], (status, message))
        alone = Path(str(f4) + BACKUP)
        f4.rename(alone)
        item = found_files()[0]
        check("an original whose video is gone is found", item["File"] == alone.name and not item["TargetExists"], item)
        check("and put back", resolve(item, "Restore")[0] == 200 and digest(f4) == digest(originals / f4.name) and not alone.exists())
        shutil.copy(o2, orphan)
        check("an original can be deleted, the video untouched",
              resolve(found_files()[0], "Delete")[0] == 200 and not orphan.exists() and digest(f2) == digest(o2))

        print("A queue of cuts")
        for record in cuts()["Pending"]:
            act(record, "Restore")
        enqueue = lambda item, mode, start=10.3, end=17.2: cut(item, start, end, mode)
        for f, o in ((f1, o1), (f2, o2), (f3, o3)):
            shutil.copy(o, f)
        call("POST", "/Library/Refresh", token=admin)
        time.sleep(3)
        wait("library scan", tasks_idle)
        first = enqueue(e2, "precise")
        second = enqueue(e1, "precise")
        third = enqueue(e3, "fast")
        state = cuts()
        check("three cuts accepted: one made, two waiting in order",
              (first[0], second[0], third[0]) == (200, 200, 200) and state["Job"]["EpisodeId"] == e2["Id"] and state["Job"]["State"] == "running"
              and [(q["EpisodeId"], q["Position"]) for q in state["Queue"]] == [(e1["Id"], 1), (e3["Id"], 2)], (first, state))
        status, message = enqueue(e1, "fast")
        check("an episode waiting cannot be asked again", status == 400 and "dans la file" in str(message), (status, message))
        check("nor planned", plan(e1, 10.3, 17.2)[0] == 400)
        waiting = state["Queue"][1]
        check("simple user cannot unqueue: 403", call("DELETE", f"/CustomMetadata/Intros/FileCut/Queue/{waiting['Id']}", token=plain)[0] == 403)
        check("taken out of the queue", call("DELETE", f"/CustomMetadata/Intros/FileCut/Queue/{waiting['Id']}", token=admin)[0] == 200)
        check("unknown queued cut: 404", call("DELETE", f"/CustomMetadata/Intros/FileCut/Queue/{'0' * 32}", token=admin)[0] == 404)
        wait("queue", finished)
        check("the two others were made, the removed one was not",
              pending(e1) and pending(e2) and not pending(e3) and digest(f3) == digest(o3) and not Path(str(f3) + BACKUP).exists(), cuts())
        for record in cuts()["Pending"]:
            act(record, "Restore")

        enqueue(e2, "precise")
        enqueue(e1, "fast")
        os.utime(f1, (time.time() + 60, time.time() + 60))
        wait("queue", finished)
        failed = {j["EpisodeId"]: j for j in cuts()["Failed"]}
        check("a file changed while waiting is left alone, with the reason",
              e1["Id"] in failed and "depuis la demande" in failed[e1["Id"]]["Error"] and pending(e2) and not pending(e1), cuts())
        call("POST", f"/CustomMetadata/Intros/FileCut/Failures/{e1['Id']}/Dismiss", token=admin)
        for record in cuts()["Pending"]:
            act(record, "Restore")

        enqueue(e2, "precise")
        enqueue(e1, "fast")
        call("POST", "/CustomMetadata/Intros/FileCut/Cancel", token=admin)
        wait("queue", finished)
        check("cancelling the cut being made lets the next one go", pending(e1) and not pending(e2) and digest(f2) == digest(o2), cuts())
        for record in cuts()["Pending"]:
            act(record, "Restore")

        container = os.environ.get("CM_UI_CONTAINER")
        if container:
            enqueue(e2, "precise")
            enqueue(e1, "fast")
            subprocess.run(["docker", "restart", container], check=True, capture_output=True)

            def back():
                global admin
                try:
                    status, body = call("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": "admin"})
                    if status != 200:
                        return False
                    admin = body["AccessToken"]
                    return call("GET", "/CustomMetadata/Intros/FileCut", token=admin)[0] == 200
                except OSError:
                    return False

            wait("the server back", back, 180)
            wait("the queue taken up again", lambda: finished() and len(cuts()["Pending"]) == 2, 180)
            check("after a restart both queued cuts are made", pending(e1) and pending(e2) and not list(season.glob("*.intro-cut"))
                  and digest(Path(str(f2) + BACKUP)) == digest(o2), cuts())
            for record in cuts()["Pending"]:
                act(record, "Restore")
        else:
            print("  (restart not tried: set CM_UI_CONTAINER)")

        print("Cancelling")
        status, job = cut(e2, 10.3, 17.2, "precise")
        cancelled = call("POST", "/CustomMetadata/Intros/FileCut/Cancel", token=admin)[0]
        job = wait("cancel", finished)
        check("cancelled before the end", cancelled == 200 and job["State"] == "cancelled", (cancelled, job))
        check("nothing changed, nothing left", digest(f2) == digest(o2) and not list(season.glob("*.intro-*")))
        check("nothing to cancel: 404", call("POST", "/CustomMetadata/Intros/FileCut/Cancel", token=admin)[0] == 404)
    finally:
        print("Cleaning up")
        os.chmod(season, 0o755) if season.exists() else None
        if intro_id:
            call("DELETE", f"/CustomMetadata/Intros/{intro_id}", token=admin)
        if user_id:
            call("DELETE", f"/Users/{user_id}", token=admin)
        for waiting in cuts()["Queue"]:
            call("DELETE", f"/CustomMetadata/Intros/FileCut/Queue/{waiting['Id']}", token=admin)
        call("POST", "/CustomMetadata/Intros/FileCut/Cancel", token=admin)
        time.sleep(2)
        for record in cuts()["Pending"]:
            act(record, "Validate" if record["Changed"] else "Restore")
        shutil.rmtree(series_dir, ignore_errors=True)
        call("POST", "/Library/Refresh", token=admin)

print(f"\n{checks - failures}/{checks} checks ok")
sys.exit(1 if failures else 0)
