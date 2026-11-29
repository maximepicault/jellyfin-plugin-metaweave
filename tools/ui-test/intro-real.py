#!/usr/bin/env python3
"""End-to-end test of the intro detection against the test Jellyfin.

    intro-real.py <url> <host_media_dir>

<host_media_dir> is the folder mounted as /media in the container (the bench's
$CM_UI_WORK/media). The script adds a series with generated videos to it, uses
the REST API of the plugin and Jellyfin's segments, then removes everything.
Needs ffmpeg on the host.
"""

import json
import shutil
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
from intro_gen import Segment, encode  # noqa: E402

if len(sys.argv) != 3:
    sys.exit(__doc__)
URL, MEDIA = sys.argv[1].rstrip("/"), Path(sys.argv[2])
CLIENT = 'MediaBrowser Client="ui-test", Device="intro", DeviceId="cm-intro-test", Version="1.0"'
TICKS = 10_000_000
checks = failures = 0


def check(label, ok, detail=""):
    global checks, failures
    checks += 1
    failures += not ok
    print(f"  {'ok  ' if ok else 'FAIL'} {label}" + ("" if ok or not detail else f"  -> {detail}"))


def call(method, path, body=None, token=None, raw=None):
    headers = {"Authorization": f'MediaBrowser Token="{token}"' if token else CLIENT}
    data = raw
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    elif raw is not None:
        headers["Content-Type"] = "application/octet-stream"
    request = urllib.request.Request(URL + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=120) as response:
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


def wait(what, probe, seconds=240):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        value = probe()
        if value:
            return value
        time.sleep(1)
    sys.exit(f"timeout: {what}")


admin = login("admin", "admin")


def items(kind):
    return call("GET", f"/Items?IncludeItemTypes={kind}&Recursive=true&Fields=Path", token=admin)[1]["Items"]


def episodes():
    """{file stem: item} of the test series' episodes whose length is known"""
    return {Path(i["Path"]).stem: i for i in items("Episode")
            if "/Intro Test/" in i.get("Path", "") and i.get("RunTimeTicks")}


def tasks_idle():
    return all(t["State"] == "Idle" for t in call("GET", "/ScheduledTasks", token=admin)[1])


def scan(expected):
    call("POST", "/Library/Refresh", token=admin)
    time.sleep(3)
    wait("library scan", tasks_idle)
    return wait(f"{expected} test episodes", lambda: (e := episodes()) and len(e) == expected and e)


def run_segment_task():
    task = next(t for t in call("GET", "/ScheduledTasks", token=admin)[1] if t["Key"] == "TaskExtractMediaSegments")
    call("POST", f"/ScheduledTasks/Running/{task['Id']}", token=admin)
    time.sleep(2)
    wait("media segment task", tasks_idle)


def segments(item):
    status, body = call("GET", f"/MediaSegments/{item['Id']}?includeSegmentTypes=Intro", token=admin)
    if status != 200:
        return f"HTTP {status}"
    return [(s["StartTicks"] / TICKS, s["EndTicks"] / TICKS) for s in body["Items"]]


def one_segment(label, item, start, end, tolerance=0.1):
    got = segments(item)
    ok = isinstance(got, list) and len(got) == 1 and abs(got[0][0] - start) <= tolerance and abs(got[0][1] - end) <= tolerance
    check(f"{label}: one Intro segment {start} -> {end}", ok, got)


def rows(item_id):
    return {r["Id"]: r for r in call("GET", f"/CustomMetadata/Intros/{item_id}/Episodes", token=admin)[1]}


def analyze(item_id, force=False):
    status, _ = call("POST", f"/CustomMetadata/Intros/{item_id}/Analyze?force={str(force).lower()}", token=admin)
    wait("analysis", idle)
    return status


def idle():
    status = call("GET", "/CustomMetadata/Intros/Status", token=admin)[1]
    return not status["Running"] and not status["Queued"]


series_dir = MEDIA / "series" / "Intro Test"
user_id = None
with tempfile.TemporaryDirectory(prefix="intro-real-") as tmp:
    work = Path(tmp)
    seasons = [series_dir / "Season 01", series_dir / "Season 02"]
    try:
        print("Test videos")
        intro_a, intro_b, body = Segment(1, 24.0), Segment(3, 20.0), Segment(10, 60.0)

        def cold(seconds):
            return Segment(int(seconds * 100), seconds)

        for folder in seasons:
            folder.mkdir(parents=True, exist_ok=True)

        def make(season, number, parts):
            encode("ffmpeg", seasons[season - 1], f"Intro Test S{season:02d}E{number:02d}", parts)

        make(1, 1, [intro_a, body])
        make(1, 2, [cold(37.32), intro_a, body])
        make(1, 3, [cold(45.0), body])
        make(2, 1, [cold(15.0), intro_b, body])
        clip_a = Path(encode("ffmpeg", work, "clip-a", [intro_a], size="480x270"))
        clip_b = Path(encode("ffmpeg", work, "clip-b", [intro_b]))
        clip_short = Path(encode("ffmpeg", work, "clip-short", [Segment(4, 2.0)]))

        found = scan(4)
        series = next(s for s in items("Series") if s.get("Path", "").endswith("/Intro Test"))
        season2 = next(s for s in items("Season") if s.get("Path", "").endswith("/Intro Test/Season 02"))
        e1, e2, e3, e4 = (found[f"Intro Test S{s:02d}E{n:02d}"] for s, n in ((1, 1), (1, 2), (1, 3), (2, 1)))

        print("Access and refusals")
        check("no token: 401", call("GET", "/CustomMetadata/Intros")[0] == 401)
        _, user = call("POST", "/Users/New", {"Name": "intro-test-user", "Password": "intro-test-user"}, token=admin)
        user_id = user["Id"]
        plain = login("intro-test-user", "intro-test-user")
        check("simple user: 403", call("GET", "/CustomMetadata/Intros", token=plain)[0] == 403)
        status, message = call("POST", f"/CustomMetadata/Intros/{series['Id']}", token=admin, raw=b"not a video" * 20)
        check("not a video: 400 with a French message", status == 400 and "Format non reconnu" in str(message), (status, message))
        status, message = call("POST", f"/CustomMetadata/Intros/{series['Id']}", token=admin, raw=clip_short.read_bytes())
        check("2 s clip: 400", status == 400 and "entre 3 et 180 secondes" in str(message), (status, message))
        status, _ = call("POST", f"/CustomMetadata/Intros/{e1['Id']}", token=admin, raw=clip_a.read_bytes())
        check("clip on an episode: 404", status == 404, status)

        print("Clips and analysis")
        status, info = call("POST", f"/CustomMetadata/Intros/{series['Id']}", token=admin, raw=clip_a.read_bytes())
        check("series clip accepted, 24 s", status == 200 and abs(info["DurationSeconds"] - 24) < 0.2, (status, info))
        status, info = call("POST", f"/CustomMetadata/Intros/{season2['Id']}", token=admin, raw=clip_b.read_bytes())
        check("season clip accepted", status == 200 and info["Episodes"] == 1, (status, info))
        check("before the analysis: pending", rows(series["Id"])[e2["Id"]]["State"] == "pending")
        check("analysis of the series starts", analyze(series["Id"]) == 200)
        analyze(season2["Id"])
        table = rows(series["Id"])
        for label, item, start in (("E01", e1, 0.0), ("E02", e2, 37.32)):
            row = table[item["Id"]]
            check(f"{label} found at {start}", row["State"] == "found" and abs(row["Start"] - start) <= 0.1
                  and abs(row["End"] - start - 24) <= 0.3, row)
            one_segment(label, item, start, start + 24, 0.3)
        check("E03 without intro: absent", table[e3["Id"]]["State"] == "absent", table[e3["Id"]])
        check("E03 has no segment", segments(e3) == [], segments(e3))
        row = table[e4["Id"]]
        check("season 2 uses its own clip", row["State"] == "found" and row["ClipItemId"] == season2["Id"]
              and abs(row["Start"] - 15) <= 0.1, row)
        one_segment("S02E01", e4, 15, 35, 0.3)
        overview = {c["ItemId"]: c for c in call("GET", "/CustomMetadata/Intros", token=admin)[1]["Clips"]}
        check("counts of the series leave season 2 to its clip",
              overview[series["Id"]]["Episodes"] == 3 and overview[series["Id"]]["Counts"] == {"found": 2, "absent": 1},
              overview[series["Id"]])

        print("Jellyfin's own segment task")
        before = segments(e2)
        run_segment_task()
        check("same segment, not duplicated", segments(e2) == before, (before, segments(e2)))

        print("Corrections")
        status, row = call("PUT", f"/CustomMetadata/Intros/Episodes/{e2['Id']}", {"Start": 40, "End": 55.5}, token=admin)
        check("manual times accepted", status == 200 and row["State"] == "manual", (status, row))
        one_segment("manual", e2, 40, 55.5, 0.001)
        run_segment_task()
        one_segment("manual kept by the task", e2, 40, 55.5, 0.001)
        status, message = call("PUT", f"/CustomMetadata/Intros/Episodes/{e2['Id']}", {"Start": 50, "End": 40}, token=admin)
        check("end before start: 400", status == 400, (status, message))
        analyze(series["Id"], force=True)
        one_segment("manual kept by a forced analysis", e2, 40, 55.5, 0.001)
        status, row = call("PUT", f"/CustomMetadata/Intros/Episodes/{e2['Id']}", {"Ignored": True}, token=admin)
        check("ignored episode: no segment", row["State"] == "ignored" and segments(e2) == [], (row, segments(e2)))
        status, row = call("PUT", f"/CustomMetadata/Intros/Episodes/{e2['Id']}", {}, token=admin)
        check("empty choice: back to the detection", row["State"] == "found", row)
        one_segment("detection restored", e2, 37.32, 61.32, 0.3)

        print("New and replaced files")
        make(1, 4, [cold(12.0), intro_a, body])
        make(1, 3, [cold(20.0), intro_a, body])
        found = scan(5)
        run_segment_task()
        one_segment("new episode, no action needed", found["Intro Test S01E04"], 12, 36, 0.3)
        one_segment("replaced file analysed again", found["Intro Test S01E03"], 20, 44, 0.3)

        print("Cutting a clip out of an episode")

        def cut(scope, episode, start, end, token=admin):
            return call("POST", f"/CustomMetadata/Intros/{scope}/Cut",
                        {"EpisodeId": episode["Id"], "Start": start, "End": end, "SearchMinutes": 10}, token=token)

        check("simple user: 403", cut(series["Id"], e2, 37.32, 61.32, plain)[0] == 403)
        check("clip file without a token: 401", call("GET", f"/CustomMetadata/Intros/{series['Id']}/Clip")[0] == 401)
        status, message = cut(series["Id"], e2, 37, 39)
        check("2 s cut: 400", status == 400 and "entre 3 et 180 secondes" in str(message), (status, message))
        status, message = cut(series["Id"], e2, 100, 150)
        check("end after the episode: 400", status == 400 and "dépasse" in str(message), (status, message))
        other = next(i for i in items("Episode") if "/Intro Test/" not in i.get("Path", "/Intro Test/"))
        status, message = cut(series["Id"], other, 1, 10)
        check("episode of another series: 400", status == 400 and "n'appartient pas" in str(message), (status, message))
        status, info = cut(series["Id"], e2, 37.32, 61.32)
        check("cut accepted, 24 s", status == 200 and abs(info["DurationSeconds"] - 24) < 0.2, (status, info))
        analyze(series["Id"])
        one_segment("cut clip: found in the episode it comes from", e2, 37.32, 61.32, 0.1)
        one_segment("cut clip: found in another episode", found["Intro Test S01E04"], 12, 36, 0.1)

        print("A 3 second clip, on harder files")
        status, info = cut(series["Id"], e2, 37.32, 40.32)
        check("3 s cut accepted", status == 200 and abs(info["DurationSeconds"] - 3) < 0.1, (status, info))
        encode("ffmpeg", seasons[0], "Intro Test S01E05", [cold(51.2), intro_a, body], size="256x144", audio_delay=1.5,
               audio_args=("-c:a", "libopus", "-b:a", "48k"), video_args=("-crf", "36", "-r", "24000/1001"))
        make(1, 6, [cold(28.4), intro_a, body])
        encode("ffmpeg", seasons[0], "Intro Test S01E07", [cold(28.4), intro_a, body], noise={1: 8})
        encode("ffmpeg", seasons[0], "Intro Test S01E08", [cold(33.0), intro_a, body],
               audio_args=("-c:a", "aac", "-b:a", "64k", "-af", "volume=-18dB,lowpass=f=1800"), picture_filter="lutyuv=y=val+30,")
        make(1, 9, [cold(75.0), body])
        found = scan(10)
        analyze(series["Id"])
        table = rows(series["Id"])
        for number, start, label in ((1, 0.0, "at the very start"), (4, 12.0, "plain"), (5, 51.2, "low resolution, Opus, late audio"),
                                     (6, 28.4, "plain"), (7, 28.4, "voice-over"), (8, 33.0, "quiet, muffled, brighter")):
            episode = found[f"Intro Test S01E{number:02d}"]
            row = table[episode["Id"]]
            check(f"3 s: E{number:02d} {label}: found at {start}", row["State"] == "found" and abs(row["Start"] - start) <= 0.1, row)
        row = table[found["Intro Test S01E09"]["Id"]]
        check("3 s: episode without the intro: absent", row["State"] == "absent", row)

        print("Removing clips")
        status, _ = call("DELETE", f"/CustomMetadata/Intros/{season2['Id']}", token=admin)
        wait("apply", idle)
        check("season clip removed", status == 200, status)
        check("season 2 falls back to the series clip: no segment left",
              segments(e4) == [] and rows(series["Id"])[e4["Id"]]["State"] == "absent",
              (segments(e4), rows(series["Id"])[e4["Id"]]))
        status, _ = call("DELETE", f"/CustomMetadata/Intros/{series['Id']}", token=admin)
        wait("apply", idle)
        left = {item["Name"]: segments(item) for item in episodes().values() if segments(item)}
        check("series clip removed: no segment left", status == 200 and not left, left)
        check("no clip listed", call("GET", "/CustomMetadata/Intros", token=admin)[1]["Clips"] == [])
        check("removing it again: 404", call("DELETE", f"/CustomMetadata/Intros/{series['Id']}", token=admin)[0] == 404)
    finally:
        print("Cleaning up")
        for clip in (call("GET", "/CustomMetadata/Intros", token=admin)[1] or {}).get("Clips", []):
            call("DELETE", f"/CustomMetadata/Intros/{clip['ItemId']}", token=admin)
        if user_id:
            call("DELETE", f"/Users/{user_id}", token=admin)
        shutil.rmtree(series_dir, ignore_errors=True)
        call("POST", "/Library/Refresh", token=admin)

print(f"\n{checks - failures}/{checks} checks ok")
sys.exit(1 if failures else 0)
