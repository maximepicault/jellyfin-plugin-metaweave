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
import urllib.parse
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
            if "/series/Intro Test" in i.get("Path", "") and i.get("RunTimeTicks")}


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


def rows(intro):
    """{episode id: line} of one intro"""
    return {r["Id"]: r for r in call("GET", f"/CustomMetadata/Intros/{intro}/Episodes", token=admin)[1]}


def analyze(intro, force=False):
    status, _ = call("POST", f"/CustomMetadata/Intros/{intro}/Analyze?force={str(force).lower()}", token=admin)
    wait("analysis", idle)
    return status


def overview():
    return call("GET", "/CustomMetadata/Intros", token=admin)[1]


def intro_of(intro):
    return next((i for i in overview()["Intros"] if i["Id"] == intro), None)


def change(intro, **fields):
    status, body = call("PUT", f"/CustomMetadata/Intros/{intro}", fields, token=admin)
    wait("apply", idle)
    return status, body


def upload(clip, name, targets, token=admin):
    query = urllib.parse.urlencode([("name", name), *(("target", t) for t in targets)])
    return call("POST", f"/CustomMetadata/Intros?{query}", token=token, raw=clip)


def idle():
    status = call("GET", "/CustomMetadata/Intros/Status", token=admin)[1]
    return not status["Running"] and not status["Queued"]


series_dirs = [MEDIA / "series" / name for name in ("Intro Test", "Intro Test Bis", "Intro Test Ter")]
main_dir, bis_dir, ter_dir = series_dirs
user_id = None
with tempfile.TemporaryDirectory(prefix="intro-real-") as tmp:
    work = Path(tmp)
    try:
        print("Test videos")
        opening_a, opening_b, logo, content = Segment(1, 24.0), Segment(3, 20.0), Segment(5, 4.0), Segment(10, 60.0)

        def cold(seconds):
            return Segment(int(seconds * 100), seconds)

        def make(series, season, number, parts, **options):
            folder = series / f"Season {season:02d}"
            folder.mkdir(parents=True, exist_ok=True)
            encode("ffmpeg", folder, f"{series.name} S{season:02d}E{number:02d}", parts, **options)

        make(main_dir, 1, 1, [opening_a, content])
        make(main_dir, 1, 2, [cold(37.32), opening_a, content])
        make(main_dir, 1, 3, [cold(45.0), content])
        make(main_dir, 2, 1, [cold(15.0), opening_b, content])
        make(bis_dir, 1, 1, [logo, content])
        make(bis_dir, 1, 2, [cold(12.0), logo, content])
        make(ter_dir, 1, 1, [logo, cold(40.0)])
        make(ter_dir, 1, 2, [cold(50.0), content])
        clip_a = Path(encode("ffmpeg", work, "clip-a", [opening_a], size="480x270"))
        clip_b = Path(encode("ffmpeg", work, "clip-b", [opening_b]))
        clip_short = Path(encode("ffmpeg", work, "clip-short", [Segment(4, 2.0)]))

        found = scan(8)

        def episode(series, season, number):
            return found[f"{series.name} S{season:02d}E{number:02d}"]

        def series_id(series):
            return next(s for s in items("Series") if s.get("Path", "").endswith("/" + series.name))["Id"]

        main, bis, ter = (series_id(d) for d in series_dirs)
        season2 = next(s for s in items("Season") if s.get("Path", "").endswith("/Intro Test/Season 02"))["Id"]
        e1, e2, e3, s2 = (episode(main_dir, s, n) for s, n in ((1, 1), (1, 2), (1, 3), (2, 1)))

        print("Access and refusals")
        check("no token: 401", call("GET", "/CustomMetadata/Intros")[0] == 401)
        _, user = call("POST", "/Users/New", {"Name": "intro-test-user", "Password": "intro-test-user"}, token=admin)
        user_id = user["Id"]
        plain = login("intro-test-user", "intro-test-user")
        check("simple user: 403", call("GET", "/CustomMetadata/Intros", token=plain)[0] == 403)
        status, message = upload(b"not a video" * 20, "x", [main])
        check("not a video: 400 with a French message", status == 400 and "Format non reconnu" in str(message), (status, message))
        status, message = upload(clip_short.read_bytes(), "x", [main])
        check("2 s clip: 400", status == 400 and "entre 3 et 180 secondes" in str(message), (status, message))
        status, message = upload(clip_a.read_bytes(), "x", [e1["Id"]])
        check("an episode as target: 400", status == 400 and "Série ou saison introuvable" in str(message), (status, message))
        check("nothing stored by the refusals", overview()["Intros"] == [])

        print("Two intros and their analysis")
        status, info = upload(clip_a.read_bytes(), "Opening A", [main])
        check("opening A created for the series", status == 200 and info["Name"] == "Opening A" and abs(info["DurationSeconds"] - 24) < 0.2, (status, info))
        a = info["Id"]
        status, info = upload(clip_b.read_bytes(), "", [season2])
        check("opening B for season 2, named after its series", status == 200 and info["Name"] == "Intro de Intro Test", (status, info))
        b = info["Id"]
        check("before the analysis: pending", rows(a)[e2["Id"]]["State"] == "pending")
        check("analysis starts", analyze(a) == 200)
        analyze(b)
        table = rows(a)
        for label, item, start in (("E01", e1, 0.0), ("E02", e2, 37.32)):
            row = table[item["Id"]]
            check(f"{label} found at {start}", row["State"] == "found" and abs(row["Start"] - start) <= 0.1
                  and abs(row["End"] - start - 24) <= 0.3, row)
            one_segment(label, item, start, start + 24, 0.3)
        check("E03 without intro: absent", table[e3["Id"]]["State"] == "absent", table[e3["Id"]])
        check("E03 has no segment", segments(e3) == [], segments(e3))
        check("season 2 is searched for both: the series' absent, its own found",
              table[s2["Id"]]["State"] == "absent" and rows(b)[s2["Id"]]["State"] == "found", (table[s2["Id"]], rows(b)))
        one_segment("S02E01", s2, 15, 35, 0.3)
        lines = {i["Id"]: i for i in overview()["Intros"]}
        check("counts per intro", lines[a]["Counts"] == {"found": 2, "absent": 2} and lines[b]["Counts"] == {"found": 1}, lines)
        line = next(s for s in overview()["Series"] if s["Id"] == main)
        check("the series lists both intros", sorted(line["IntroIds"]) == sorted([a, b]) and line["Episodes"] == 4, line)
        _, series_rows = call("GET", f"/CustomMetadata/Intros/Series/{main}/Episodes", token=admin)
        check("series view: one line per episode and intro", len(series_rows) == 5, len(series_rows))

        print("Jellyfin's own segment task")
        before = segments(e2)
        run_segment_task()
        check("same segment, not duplicated", segments(e2) == before, (before, segments(e2)))

        print("Corrections")

        def choose(item, intro, body):
            return call("PUT", f"/CustomMetadata/Intros/Episodes/{item['Id']}/{intro}", body, token=admin)

        status, row = choose(e2, a, {"Start": 40, "End": 55.5})
        check("manual times accepted", status == 200 and row["State"] == "manual", (status, row))
        one_segment("manual", e2, 40, 55.5, 0.001)
        run_segment_task()
        one_segment("manual kept by the task", e2, 40, 55.5, 0.001)
        status, message = choose(e2, a, {"Start": 50, "End": 40})
        check("end before start: 400", status == 400, (status, message))
        status, message = choose(e2, b, {"Ignored": True})
        check("an intro the episode does not use: 400", status == 400 and "ne concerne pas" in str(message), (status, message))
        analyze(a, force=True)
        one_segment("manual kept by a forced analysis", e2, 40, 55.5, 0.001)
        status, row = choose(e2, a, {"Ignored": True})
        check("ignored: no segment", row["State"] == "ignored" and segments(e2) == [], (row, segments(e2)))
        status, row = choose(e2, a, {})
        check("empty choice: back to the detection", row["State"] == "found", row)
        one_segment("detection restored", e2, 37.32, 61.32, 0.3)

        print("New and replaced files")
        make(main_dir, 1, 4, [cold(12.0), opening_a, content])
        make(main_dir, 1, 3, [cold(20.0), opening_a, content])
        found = scan(9)
        run_segment_task()
        one_segment("new episode, no action needed", episode(main_dir, 1, 4), 12, 36, 0.3)
        one_segment("replaced file analysed again", episode(main_dir, 1, 3), 20, 44, 0.3)

        print("A logo shared between series")

        def cut(body, intro=None, token=admin):
            return call("POST", f"/CustomMetadata/Intros/{intro + '/' if intro else ''}Cut", body, token=token)

        source = episode(bis_dir, 1, 1)
        base = {"EpisodeId": source["Id"], "Start": 0, "End": 4, "Name": "Studio Test", "SearchMinutes": 10}
        check("simple user: 403", cut(base, token=plain)[0] == 403)
        status, message = cut({**base, "End": 2})
        check("2 s cut: 400", status == 400 and "entre 3 et 180 secondes" in str(message), (status, message))
        status, message = cut({**base, "Start": 50, "End": 150})
        check("end after the episode: 400", status == 400 and "dépasse" in str(message), (status, message))
        status, info = cut(base)
        check("logo cut, without series yet", status == 200 and info["Targets"] == [] and abs(info["DurationSeconds"] - 4) < 0.1, (status, info))
        shared = info["Id"]
        check("without series: no episode", rows(shared) == {} and intro_of(shared)["Episodes"] == 0)
        check("clip file without a token: 401", call("GET", f"/CustomMetadata/Intros/{shared}/Clip")[0] == 401)
        status, search = call("POST", f"/CustomMetadata/Intros/{shared}/Search", token=admin)
        check("automatic search starts", status == 200 and search["Total"] > 4, (status, search))
        search = wait("search", lambda: (s := call("GET", f"/CustomMetadata/Intros/{shared}/Search", token=admin)[1]) and not s["Running"] and s)
        heard = {m["Name"]: (m["Found"], m["Tried"]) for m in search["Matches"]}
        check("search: the two series that carry the logo, and only them",
              heard == {"Intro Test Bis": (2, 2), "Intro Test Ter": (1, 2)}, heard)
        check("the search changes nothing", segments(source) == [] and intro_of(shared)["Targets"] == [])
        status, info = change(shared, Targets=[bis, ter])
        check("two series chosen", status == 200 and len(info["Targets"]) == 2, (status, info))
        analyze(shared)
        one_segment("Bis E01", episode(bis_dir, 1, 1), 0, 4, 0.1)
        one_segment("Bis E02", episode(bis_dir, 1, 2), 12, 16, 0.1)
        one_segment("Ter E01", episode(ter_dir, 1, 1), 0, 4, 0.1)
        check("Ter E02: absent", rows(shared)[episode(ter_dir, 1, 2)["Id"]]["State"] == "absent")

        print("Logo then opening: one passage to skip")
        make(main_dir, 1, 5, [cold(8.0), logo, Segment(99, 0.4), opening_a, content])
        found = scan(10)
        change(shared, Targets=[bis, ter, main])
        analyze(shared)
        analyze(a)
        one_segment("S01E05 joins the logo and the opening", episode(main_dir, 1, 5), 8, 36.4, 0.3)
        both = {r["IntroId"]: r["State"] for r in call("GET", f"/CustomMetadata/Intros/Series/{main}/Episodes", token=admin)[1]
                if r["Id"] == episode(main_dir, 1, 5)["Id"]}
        check("each intro keeps its own result", both == {a: "found", shared: "found"}, both)
        choose(episode(main_dir, 1, 5), shared, {"Ignored": True})
        one_segment("logo refused there: the opening alone", episode(main_dir, 1, 5), 12.4, 36.4, 0.3)

        print("All series, renaming, removing series")
        status, info = change(shared, Name="Studio Renommé", AllSeries=True)
        check("renamed, searched everywhere", info["Name"] == "Studio Renommé" and info["AllSeries"], info)
        everywhere = intro_of(shared)["Episodes"]
        check("all series: every episode of the library counts", everywhere > 10, everywhere)
        status, info = change(shared, AllSeries=False, Targets=[ter])
        check("back to one series", intro_of(shared)["Episodes"] == 2)
        check("series left: their segments are removed", segments(episode(bis_dir, 1, 1)) == [], segments(episode(bis_dir, 1, 1)))
        one_segment("series kept", episode(ter_dir, 1, 1), 0, 4, 0.1)
        one_segment("the opening stays where the logo left", episode(main_dir, 1, 5), 12.4, 36.4, 0.3)

        print("Replacing a clip")
        status, info = cut({"EpisodeId": episode(main_dir, 1, 2)["Id"], "Start": 37.32, "End": 40.32}, intro=a)
        check("opening A replaced by a 3 s cut, name and series kept",
              status == 200 and info["Name"] == "Opening A" and len(info["Targets"]) == 1 and abs(info["DurationSeconds"] - 3) < 0.1, (status, info))
        check("its results wait for a new analysis", rows(a)[e2["Id"]]["State"] == "pending")
        encode("ffmpeg", main_dir / "Season 01", "Intro Test S01E06", [cold(51.2), opening_a, content], size="256x144", audio_delay=1.5,
               audio_args=("-c:a", "libopus", "-b:a", "48k"), video_args=("-crf", "36", "-r", "24000/1001"))
        make(main_dir, 1, 7, [cold(28.4), opening_a, content], noise={1: 8})
        make(main_dir, 1, 8, [cold(33.0), opening_a, content], picture_filter="lutyuv=y=val+30,",
             audio_args=("-c:a", "aac", "-b:a", "64k", "-af", "volume=-18dB,lowpass=f=1800"))
        make(main_dir, 1, 9, [cold(75.0), content])
        found = scan(14)
        analyze(a)
        table = rows(a)
        for number, start, label in ((1, 0.0, "at the very start"), (4, 12.0, "plain"), (6, 51.2, "low resolution, Opus, late audio"),
                                     (7, 28.4, "voice-over"), (8, 33.0, "quiet, muffled, brighter")):
            row = table[episode(main_dir, 1, number)["Id"]]
            check(f"3 s: E{number:02d} {label}: found at {start}", row["State"] == "found" and abs(row["Start"] - start) <= 0.1, row)
        row = table[episode(main_dir, 1, 9)["Id"]]
        check("3 s: episode without the intro: absent", row["State"] == "absent", row)

        print("Removing intros")
        for intro in (a, b, shared):
            check(f"removed", call("DELETE", f"/CustomMetadata/Intros/{intro}", token=admin)[0] == 200)
        wait("apply", idle)
        left = {item["Name"]: segments(item) for item in episodes().values() if segments(item)}
        check("no segment left", not left, left)
        check("no intro listed", overview()["Intros"] == [] and overview()["Series"] == [])
        check("removing one again: 404", call("DELETE", f"/CustomMetadata/Intros/{a}", token=admin)[0] == 404)
    finally:
        print("Cleaning up")
        for intro in (overview() or {}).get("Intros", []):
            call("DELETE", f"/CustomMetadata/Intros/{intro['Id']}", token=admin)
        if user_id:
            call("DELETE", f"/Users/{user_id}", token=admin)
        for folder in series_dirs:
            shutil.rmtree(folder, ignore_errors=True)
        call("POST", "/Library/Refresh", token=admin)

print(f"\n{checks - failures}/{checks} checks ok")
sys.exit(1 if failures else 0)
