import ctypes as c
from contextlib import closing
from functools import partial
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import sys
import tempfile
from threading import Thread
import time
from urllib.parse import parse_qs, urlsplit

from apple_sample_fixture import ROOT
from close_dialog_regression import ui
from search_regression import wait_ui, physical_click
from playback_fixture import Handler, Server
import window_regression as q


TITLE = "画质验收样片"
DECODER_ERROR = "此杜比专用线路将在后续版本提供，请切换普通画质。"


class ColorHandler(Handler):
    def respond(self, include_body):
        address = urlsplit(self.path)
        self.server.requests.append((self.command, address.path))
        if address.path in ("/fixed.mp4", "/pattern.mp4", "/silent.mp4"):
            if address.path == "/silent.mp4" and getattr(self.server, "offline", False):
                return self.send_error(503)
            data = (ROOT / address.path.lstrip("/")).read_bytes()
            if request_range := re.fullmatch(r"bytes=(\d+)-(\d*)", self.headers.get("Range", "")):
                start = int(request_range[1])
                end = min(int(request_range[2] or len(data) - 1), len(data) - 1)
                if start > end:
                    return self.send_payload(416, "video/mp4", b"", include_body, **{"Content-Range": f"bytes */{len(data)}"})
                return self.send_payload(206, "video/mp4", data[start:end + 1], include_body,
                                         **{"Content-Range": f"bytes {start}-{end}/{len(data)}"})
            return self.send_payload(200, "video/mp4", data, include_body, **{"Accept-Ranges": "bytes"})
        if address.path == "/dolby-only.m3u8":
            master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=4577671,VIDEO-RANGE=PQ,CODECS=\"dvh1.05.01\",RESOLUTION=1280x720\ndolby/test.m3u8\n"
            return self.send_payload(200, "application/vnd.apple.mpegurl", master.encode(), include_body)
        if address.path == "/pattern.m3u8":
            master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2500000,VIDEO-RANGE=PQ,CODECS=\"hvc1.1.6.L93.B0\",RESOLUTION=1280x720\npattern/index.m3u8\n"
            return self.send_payload(200, "application/vnd.apple.mpegurl", master.encode(), include_body)
        if address.path != "/api":
            return super().respond(include_body)
        args = parse_qs(address.query)
        if "play" in args:
            path = {"fixed": "fixed.mp4", "dolby": "dolby-only.m3u8", "pattern": "pattern.m3u8", "pattern-file": "pattern.mp4", "silent": "silent.mp4"}.get(args["play"][0], "test-master.m3u8")
            payload = {"url": f"http://127.0.0.1:{self.server.server_port}/{path}", "parse": 0}
        else:
            payload = {"class": [{"type_id": "1", "type_name": "自测"}], "list": [
                {"vod_id": "colors", "vod_name": TITLE, "vod_play_from": "本地验收",
                 "vod_play_url": "多变体$variants#单文件$fixed#杜比单线路$dolby#HDR彩条$pattern#彩条$pattern-file#静音$silent"}]}
        self.send_payload(200, "application/json", json.dumps(payload, ensure_ascii=False).encode(), include_body)


def progress(profile, episode=None):
    with closing(sqlite3.connect(profile / "tv.db")) as db:
        item = db.execute("SELECT MAX(position) FROM history WHERE title = ? AND subtitle LIKE ?",
                          (TITLE, f"%{episode}" if episode else "%")).fetchone()
        return item[0] or 0


def qualities(hwnd):
    q.wake_player_controls(hwnd)
    ui(hwnd, "清晰度", "expand")
    return {label: ui(hwnd, label, "menu-enabled") == "True"
            for label in ("自动", "原画（720p）")}


def verify_maximized_frame(hwnd, capture_root):
    from PIL import ImageGrab

    dwm = c.WinDLL("dwmapi", use_last_error=True)
    q.user.GetWindowLongPtrW.argtypes = [q.w.HWND, c.c_int]
    q.user.GetWindowLongPtrW.restype = c.c_longlong
    original_style = q.user.GetWindowLongPtrW(hwnd, -16)
    q.user.ShowWindow(hwnd, 3)
    q.wait_for(lambda: q.user.IsZoomed(hwnd), "maximized player window")
    time.sleep(3.5)
    rect = q.w.RECT()
    q.user.GetWindowRect(hwnd, q.c.byref(rect))
    image = ImageGrab.grab(bbox=(rect.left, rect.top, rect.right, rect.bottom), all_screens=True)
    capture = Path(capture_root) / "maximized-fixed.png"
    image.save(capture)
    frame = q.w.RECT()
    frame_result = dwm.DwmGetWindowAttribute(hwnd, 9, c.byref(frame), c.sizeof(frame))
    x = (frame.right - rect.left - 1) if frame_result == 0 else image.width - 1
    band = image.crop((x, image.height // 4, x + 1, image.height * 3 // 4)).convert("RGB")
    pixels = list(band.getdata())
    bright = sum(min(pixel) >= 180 and max(pixel) - min(pixel) <= 35 for pixel in pixels) / max(1, len(pixels))
    style = q.user.GetWindowLongPtrW(hwnd, -16)
    result = {"presenter": "overlapped-maximized", "capture": str(capture),
              "rect": [rect.left, rect.top, rect.right, rect.bottom], "style": style,
              "right_edge_light_fraction": bright}
    print(json.dumps({"maximized_frame": result}, ensure_ascii=False))
    assert style & 0x00CF0000 == 0, f"maximized player retains Win32 borders: {result}"
    assert bright <= .05, f"maximized player has a bright outer edge: {result}"
    q.user.PostMessageW(hwnd, 0x0112, 0xF120, 0)
    q.wait_for(lambda: not q.user.IsZoomed(hwnd), "restored player window")
    time.sleep(.5)
    restored_style = q.user.GetWindowLongPtrW(hwnd, -16)
    assert restored_style == original_style or restored_style == (original_style | 0x01000000), (original_style, restored_style)
    return result


def danmaku_value(profile):
    with closing(sqlite3.connect(profile / "tv.db")) as db:
        row = db.execute("SELECT value FROM settings WHERE key='playback.danmaku'").fetchone()
    if not row:
        return ""
    value = json.loads(row[0])
    return "\n".join((value.get("BlockedWords", ""), value.get("BlockedPatterns", "")))


def exercise(app, directory, server):
    custom = os.environ.get("TV_TEST_CUSTOM_COLOR") == "1"
    native_compat = os.environ.get("TV_TEST_NATIVE_COMPAT") == "1"
    base = f"http://127.0.0.1:{server.server_port}"
    profile = q.make_profile(directory, base, "desktop-color", "colors", False)
    config = {"sites": [{"key": "colors", "type": 4, "name": "画质验收", "api": base + "/api"}]}
    (profile / "config" / "last-good.json").write_text(json.dumps(config, ensure_ascii=False), encoding="utf-8")
    with closing(sqlite3.connect(profile / "tv.db")) as db, db:
        db.execute("INSERT INTO settings VALUES ('ui.animations','" + ("true" if os.environ.get("TV_TEST_MOTION") == "1" else "false") + "')")
        db.execute("INSERT INTO settings VALUES ('playback.autoNext','false')")
        if custom:
            db.execute("INSERT INTO settings VALUES ('playback.nativeAdvancedColor','false')")
            db.execute("INSERT INTO settings VALUES ('playback.colorRestoration','true')")
            db.execute("INSERT INTO settings VALUES ('playback.clarityEnhancement','true')")
            if os.environ.get("TV_TEST_SOFTWARE_DECODE") == "1":
                db.execute("INSERT INTO settings VALUES ('playback.hardware','false')")
        if native_compat:
            db.execute("INSERT OR REPLACE INTO settings VALUES ('playback.nativeAdvancedColor','false')")
            db.execute("INSERT OR REPLACE INTO settings VALUES ('playback.colorRestoration','false')")
            db.execute("INSERT OR REPLACE INTO settings VALUES ('playback.clarityEnhancement','false')")
    proc = q.launch(app, profile)
    try:
        hwnd = q.wait_for(lambda: q.find_window(proc.pid), "color test main window")
        q.log_after(profile, "Vod home ready")
        ui(hwnd, TITLE, "invoke")
        if os.environ.get("TV_TEST_DIRECT_COLOR") == "1":
            ui(hwnd, "静音" if os.environ.get("TV_TEST_SILENT") == "1" else "彩条", "invoke")
            if custom:
                q.log_after(profile, "增强视频首帧已提交:")
            else:
                time.sleep(1)
            q.wait_for(lambda: progress(profile) > 2000, "direct SDR playback history advances", 8)
            if os.environ.get("TV_TEST_MAXIMIZED_FRAME") == "1":
                verify_maximized_frame(hwnd, os.environ["TV_TEST_CAPTURE_ROOT"])
            if os.environ.get("TV_TEST_RESUME") == "1":
                saved = progress(profile)
                ui(hwnd, "返回", "invoke")
                ui(hwnd, "媒体库", "select")
                ui(hwnd, "继续观看", "select")
                wait_ui(hwnd, TITLE)
                physical_click(hwnd, TITLE)
                q.wait_for(lambda: progress(profile) > saved + 500, "history reopens the original episode position", 18)
                if os.environ.get("TV_TEST_RECONNECT") == "1":
                    resumed = progress(profile)
                    server.offline = True
                    time.sleep(4)
                    server.offline = False
                    q.wait_for(lambda: progress(profile) >= resumed + 1000, "playback reconnects without restarting", 28)
                    print(json.dumps({"history_resume_ms": saved, "reconnect_resume_ms": resumed,
                                      "after_reconnect_ms": progress(profile)}, ensure_ascii=False))
            time.sleep(.5)
            if os.environ.get("TV_TEST_GESTURES") == "1":
                q.wake_player_controls(hwnd)
                before = q.w.RECT()
                q.user.GetWindowRect(hwnd, q.c.byref(before))
                ui(hwnd, "全屏", "invoke")
                time.sleep(.35)
                fullscreen = q.w.RECT()
                q.user.GetWindowRect(hwnd, q.c.byref(fullscreen))
                assert fullscreen.right - fullscreen.left > before.right - before.left
                assert fullscreen.bottom - fullscreen.top > before.bottom - before.top
                ui(hwnd, "全屏", "invoke")
                time.sleep(.35)
                restored = q.w.RECT()
                q.user.GetWindowRect(hwnd, q.c.byref(restored))
                assert abs(restored.left - before.left) <= 2 and abs(restored.top - before.top) <= 2
                assert abs(restored.right - before.right) <= 2 and abs(restored.bottom - before.bottom) <= 2
                if "Playing->Ended" in q.log(profile):
                    ui(hwnd, "播放进度", "set", "0")
                    ui(hwnd, "播放暂停", "invoke")
                    time.sleep(.5)
                client = q.w.RECT()
                q.user.GetClientRect(hwnd, q.c.byref(client))
                point = q.w.POINT(client.right // 2, round(client.bottom * .35))
                q.user.ClientToScreen(hwnd, q.c.byref(point))
                for _ in range(2):
                    q.user.SetCursorPos(point.x, point.y)
                    q.user.mouse_event(0x0002, 0, 0, 0, 0)
                    time.sleep(.05)
                    q.user.mouse_event(0x0004, 0, 0, 0, 0)
                    paused = progress(profile)
                    time.sleep(.45)
                    assert abs(progress(profile) - paused) <= 300, "single click did not pause playback"
                    if _ == 0:
                        time.sleep(.65)
                    else:
                        q.wait_for(lambda: progress(profile) > paused + 400, "single click resumes playback", 10)
            q.wake_player_controls(hwnd)
            if os.environ.get("TV_TEST_MEDIA_INFO") == "1":
                ui(hwnd, "播放选项", "invoke")
                ui(hwnd, "显示视频信息 (I)", "toggle")
                wait_ui(hwnd, "TELEMETRY · 播放信息")
                assert json.loads(ui(hwnd, "TELEMETRY · 播放信息", "bounds"))["visible"]
                info_text = "\n".join(json.loads(ui(hwnd, "", "dump-text")))
                assert "1280×720" in info_text and "fps" in info_text, info_text
                assert "H264" in info_text and "MP4A" in info_text and ("D3D11 硬解" in info_text or "软解" in info_text), info_text
                print("media info:", info_text)
            if os.environ.get("TV_TEST_BLOCK_RULES") == "1":
                ui(hwnd, "播放选项", "invoke")
                ui(hwnd, "弹幕", "invoke")
                ui(hwnd, "管理屏蔽词", "invoke")
                ui(hwnd, "新增屏蔽词", "set", "UIA屏蔽词")
                ui(hwnd, "添加屏蔽词", "invoke")
                ui(hwnd, "屏蔽词列表")
                ui(hwnd, "保存", "invoke")
                q.wait_for(lambda: "UIA屏蔽词" in danmaku_value(profile), "block rule persisted", 10)
                ui(hwnd, "播放选项", "invoke")
                ui(hwnd, "弹幕", "invoke")
                ui(hwnd, "管理屏蔽词", "invoke")
                ui(hwnd, "删除屏蔽词", "invoke")
                ui(hwnd, "保存", "invoke")
                q.wait_for(lambda: "UIA屏蔽词" not in danmaku_value(profile), "block rule removed", 10)
            if os.environ.get("TV_TEST_OPTICS") == "1":
                q.log_after(profile, "玻璃光效初始化: profile=Cinema")
                if "motion=False" in q.log(profile):
                    print("Windows animation effects are disabled in this session; static optics verified")
                else:
                    button = json.loads(ui(hwnd, "播放暂停", "bounds"))
                    print("optics button", button)
                    assert button["visible"] and button["w"] > 0 and button["h"] > 0, button
                    q.user.SetCursorPos(round(button["x"] + button["w"] / 2), round(button["y"] + button["h"] / 2))
                    cursor = q.w.POINT()
                    q.user.GetPhysicalCursorPos(q.c.byref(cursor))
                    assert button["x"] <= cursor.x < button["x"] + button["w"] and button["y"] <= cursor.y < button["y"] + button["h"], (button, cursor.x, cursor.y)
                    q.user.mouse_event(0x0002, 0, 0, 0, 0)
                    time.sleep(.05)
                    q.user.mouse_event(0x0004, 0, 0, 0, 0)
                    q.log_after(profile, "按钮光效反馈:")
                    for index in range(360):
                        q.user.SetCursorPos(round(button["x"] + button["w"] * (.2 + .6 * (index % 20) / 19)),
                                          round(button["y"] + button["h"] * (.35 + .3 * (index % 3) / 2)))
                        time.sleep(.009)
                    q.log_after(profile, "光效交互耗时:")
            if os.environ.get("TV_TEST_PLAYER_POPUPS") == "1":
                from popup_regression import verify_player_controls
                gaps = verify_player_controls(hwnd)
                print(json.dumps({"player_popups": True, "danmaku_anchor_gap_px": gaps}, ensure_ascii=False))
            capture = os.environ.get("TV_TEST_CAPTURE")
            if capture:
                from PIL import ImageGrab
                from shot import set_topmost
                rect = q.w.RECT()
                q.user.GetWindowRect(hwnd, q.c.byref(rect))
                assert q.user.GetForegroundWindow() == hwnd, "test window is not in the foreground"
                set_topmost(hwnd, True)
                try:
                    ImageGrab.grab(bbox=(rect.left, rect.top, rect.right, rect.bottom), all_screens=True).save(capture)
                finally:
                    set_topmost(hwnd, False)
            print(q.log(profile))
            q.close(proc, hwnd)
            return
        ui(hwnd, "HDR彩条" if os.environ.get("TV_TEST_HDR_PATTERN") == "1" else "多变体", "invoke")
        selection = q.wait_for(lambda: re.search(r"HLS selected: 自动, (Pq|Sdr), 1 variants, HDR output=(True|False)", q.log(profile)),
                               "desktop selects the HLS range that can be displayed")
        hdr = selection[2] == "True"
        if os.environ.get("TV_TEST_INIT_ONLY") == "1":
            time.sleep(2)
            capture = os.environ.get("TV_TEST_CAPTURE")
            if capture:
                from PIL import ImageGrab
                from shot import set_topmost
                rect = q.w.RECT()
                q.user.GetWindowRect(hwnd, q.c.byref(rect))
                q.wake_player_controls(hwnd)
                assert q.user.GetForegroundWindow() == hwnd, "test window is not in the foreground"
                set_topmost(hwnd, True)
                try:
                    ImageGrab.grab(bbox=(rect.left, rect.top, rect.right, rect.bottom), all_screens=True).save(capture)
                finally:
                    set_topmost(hwnd, False)
            print(q.log(profile))
            q.close(proc, hwnd)
            return
        default_restoration = not native_compat
        range_name, path_prefix = ("Pq", "pq") if hdr or custom or default_restoration or native_compat and os.environ.get("TV_TEST_HDR_PATTERN") == "1" else ("Sdr", "sdr")
        assert selection[1] == range_name
        q.wait_for(lambda: progress(profile) > 2000, "decoded sample advances", 20)
        if (custom or (default_restoration and not hdr)) and not native_compat:
            q.log_after(profile, "增强视频首帧已提交:")
        expected_playlist = "/pattern/index.m3u8" if os.environ.get("TV_TEST_HDR_PATTERN") == "1" else f"/{path_prefix}/test.m3u8"
        assert ("GET", expected_playlist) in server.requests, server.requests
        assert all(not path.startswith("/dolby/") for _, path in server.requests), server.requests
        q.wake_player_controls(hwnd)
        physical_click(hwnd, "播放暂停")
        assert q.user.GetForegroundWindow() == hwnd, "player did not become foreground for hover input"
        seek_bounds = json.loads(ui(hwnd, "播放进度", "bounds"))
        for _ in range(3):
            if seek_bounds["visible"] and seek_bounds["w"] > 0:
                break
            q.wake_player_controls(hwnd)
            seek_bounds = json.loads(ui(hwnd, "播放进度", "bounds"))
        assert seek_bounds["visible"] and seek_bounds["w"] > 0, seek_bounds
        target_x = round(seek_bounds["x"] + seek_bounds["w"] * .35)
        target_y = round(seek_bounds["y"] + seek_bounds["h"] / 2)
        q.user.SetCursorPos(target_x, target_y)
        q.user.mouse_event(0x0001, 0, 0, 0, 0)
        time.sleep(.12)
        q.user.mouse_event(0x0001, 1, 0, 0, 0)
        cursor = q.w.POINT()
        q.user.GetPhysicalCursorPos(q.c.byref(cursor))
        assert seek_bounds["x"] <= cursor.x < seek_bounds["x"] + seek_bounds["w"] and seek_bounds["y"] <= cursor.y < seek_bounds["y"] + seek_bounds["h"], (seek_bounds, cursor.x, cursor.y)
        q.user.WindowFromPoint.argtypes = [q.w.POINT]
        q.user.WindowFromPoint.restype = q.w.HWND
        hit = q.user.WindowFromPoint(cursor)
        hit_pid = q.w.DWORD()
        q.user.GetWindowThreadProcessId(hit, q.c.byref(hit_pid))
        hit_class = q.c.create_unicode_buffer(256)
        q.user.GetClassNameW(hit, hit_class, len(hit_class))
        print(json.dumps({"seek": seek_bounds, "cursor": [cursor.x, cursor.y], "hit": hit,
                          "hit_pid": hit_pid.value, "app_pid": proc.pid, "hit_class": hit_class.value,
                          "foreground": q.user.GetForegroundWindow(), "hwnd": hwnd}, ensure_ascii=False))
        q.log_after(profile, "缩略图捕获成功:")
        ui(hwnd, "进度缩略图")
        ui(hwnd, "播放暂停", "invoke")
        time.sleep(.3)
        capture = os.environ.get("TV_TEST_CAPTURE")
        if capture:
            from PIL import ImageGrab
            from shot import print_window, set_topmost
            rect = q.w.RECT()
            q.user.GetWindowRect(hwnd, q.c.byref(rect))
            set_topmost(hwnd, True)
            try:
                image = ImageGrab.grab(bbox=(rect.left, rect.top, rect.right, rect.bottom), all_screens=True)
            finally:
                set_topmost(hwnd, False)
            if image is None:
                image = print_window(hwnd)
            assert image is not None
            image.save(capture)
        native_output = [line.split("LibVLC output ", 1)[1] for line in q.log(profile).splitlines() if "LibVLC output " in line]
        if hdr:
            assert any("Rec.2020 gamma:2084" in line for line in native_output), native_output
        if native_compat:
            assert any("Rec.709" in line for line in native_output), native_output
            assert "增强视频首帧已提交" not in q.log(profile)
            assert "启用智能色彩还原" not in q.log(profile)
        expected = {"自动": True, "原画（720p）": True}
        assert qualities(hwnd) == expected
        offset = len(q.log(profile))
        ui(hwnd, "清晰度", "expand")
        ui(hwnd, "原画（720p）", "toggle")
        q.log_after(profile, f"HLS selected: 原画（720p）, {range_name}, 1 variants, HDR output={hdr}", offset)
        wait_ui(hwnd, "已切换至 原画（720p）")
        ui(hwnd, "返回", "invoke")
        dolby_offset = len(q.log(profile))
        ui(hwnd, "杜比单线路", "invoke")
        q.log_after(profile, "增强视频首帧已提交:", dolby_offset)
        q.wait_for(lambda: any(path.startswith("/dolby/") for _, path in server.requests), "dolby profile 5 segment requested", 12)
        q.wait_for(lambda: progress(profile, "杜比单线路") > 1200, "dolby profile 5 playback advances smoothly", 20)
        dolby_capture = os.environ.get("TV_TEST_DOLBY_CAPTURE")
        if dolby_capture:
            from PIL import ImageGrab
            from shot import set_topmost
            rect = q.w.RECT()
            q.user.GetWindowRect(hwnd, q.c.byref(rect))
            set_topmost(hwnd, True)
            try:
                ImageGrab.grab(bbox=(rect.left, rect.top, rect.right, rect.bottom), all_screens=True).save(dolby_capture)
            finally:
                set_topmost(hwnd, False)
        ui(hwnd, "返回", "invoke")
        audio_history = os.environ.get("TV_TEST_AUDIO_HISTORY") == "1"
        episode = "彩条" if audio_history else "单文件"
        media_file = "pattern.mp4" if audio_history else "fixed.mp4"
        ui(hwnd, episode, "invoke")
        q.wait_for(lambda: ("GET", f"/{media_file}") in server.requests, "single file requested")
        q.wait_for(lambda: progress(profile, episode) > 0, "resumed direct video is actually playing", 18)
        fixed_qualities = qualities(hwnd)
        assert fixed_qualities == expected, fixed_qualities
        mark = server.requests.count(("GET", f"/{media_file}"))
        ui(hwnd, "清晰度", "expand")
        ui(hwnd, "原画（720p）", "toggle")
        assert server.requests.count(("GET", f"/{media_file}")) == mark
        assert q.close(proc, hwnd) < 4000
        print(json.dumps({"hdr_output": hdr, "hls_range": range_name, "native_output": native_output,
                          "forced_quality": "原画（720p）", "dolby_profile5_played_cleanly": True,
                          "single_file_qualities": expected, "single_file_quality_caused_new_get": False,
                          "history_position_ms": progress(profile)}, ensure_ascii=False))
    except Exception:
        capture = os.environ.get("TV_TEST_CAPTURE")
        if capture:
            from PIL import ImageGrab
            rect = q.w.RECT()
            q.user.GetWindowRect(hwnd, q.c.byref(rect))
            ImageGrab.grab(bbox=(rect.left, rect.top, rect.right, rect.bottom), all_screens=True).save(capture)
        print(q.log(profile))
        raise
    finally:
        diagnostics = os.environ.get("TV_TEST_DIAGNOSTICS")
        if diagnostics and (profile / "diagnostic.log").exists():
            shutil.copyfile(profile / "diagnostic.log", diagnostics)
        if proc.poll() is None:
            proc.terminate()
            proc.wait(timeout=12)
        database = os.environ.get("TV_TEST_DATABASE")
        if database:
            with closing(sqlite3.connect(profile / "tv.db")) as source, closing(sqlite3.connect(database)) as destination:
                source.backup(destination)


if __name__ == "__main__":
    q.user.SetProcessDpiAwarenessContext(q.c.c_void_p(-4))
    with tempfile.TemporaryDirectory(prefix="desktop-color-", dir=Path(__file__).parent) as profile:
        with Server(("127.0.0.1", 0), partial(ColorHandler, directory=ROOT)) as server:
            server.requests = []
            Thread(target=server.serve_forever, daemon=True).start()
            try:
                exercise(Path(sys.argv[1]).resolve(), Path(profile), server)
            finally:
                server.shutdown()
