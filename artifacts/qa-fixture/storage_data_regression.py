from contextlib import closing
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import threading
import time

import window_regression as q
from close_dialog_regression import ui


def setting(profile, key):
    with closing(sqlite3.connect(profile / "tv.db")) as db:
        row = db.execute("SELECT value FROM settings WHERE key=?", (key,)).fetchone()
        return row[0] if row else None


def count(profile, table):
    with closing(sqlite3.connect(profile / "tv.db")) as db:
        return db.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0]


def exercise(app, base, root):
    profile = q.make_profile(root, base, "storage-data", "available", False)
    retained = {
        "source.homeSite": "available",
        "cloud.quark.credential": "fixture-only",
        "ai.bailian.apiKey": "fixture-only",
        "search.history": '["保留搜索"]',
        "local.folders": '["C:/fixture-library"]',
    }
    with closing(sqlite3.connect(profile / "tv.db")) as db, db:
        db.executemany("INSERT OR REPLACE INTO settings VALUES (?,?)", retained.items())
        db.executemany("INSERT INTO settings VALUES (?,?)", [
            ("ui.animations", "false"), ("playback.volume", "33"), ("playback.danmaku", '{"BlockedWords":"自定义"}')
        ])
        db.executescript("""
            CREATE TABLE history (id TEXT PRIMARY KEY, title TEXT NOT NULL, picture TEXT NOT NULL, kind TEXT NOT NULL,
                subtitle TEXT NOT NULL, position INTEGER NOT NULL, duration INTEGER NOT NULL, updated INTEGER NOT NULL, request TEXT NOT NULL);
            CREATE TABLE favorites (id TEXT PRIMARY KEY, title TEXT NOT NULL, picture TEXT NOT NULL, kind TEXT NOT NULL,
                subtitle TEXT NOT NULL, added INTEGER NOT NULL, data TEXT NOT NULL);
            CREATE TABLE downloads (path TEXT PRIMARY KEY, title TEXT NOT NULL, episode TEXT NOT NULL, added INTEGER NOT NULL);
        """)
        db.execute("INSERT INTO history VALUES ('history','历史节目','','Vod','第一集',12000,60000,1,'{}')")
        db.execute("INSERT INTO favorites VALUES ('favorite','收藏节目','','Vod','第一集',1,'{}')")
        db.execute("INSERT INTO downloads VALUES ('C:/fixture.mp4','下载节目','第一集',1)")
    proc = q.launch(app, profile)
    try:
        hwnd = q.wait_for(lambda: q.find_window(proc.pid), "storage test window")
        q.log_after(profile, "Vod home ready")
        ui(hwnd, "设置", "invoke")
        ui(hwnd, "存储", "select")
        ui(hwnd, "数据目录与占用统计")
        ui(hwnd, "设置内容", "scroll-bottom")
        ui(hwnd, "用户数据管理", "expand")
        ui(hwnd, "恢复默认设置", "invoke")
        ui(hwnd, "恢复默认", "invoke")
        q.wait_for(lambda: setting(profile, "playback.volume") is None, "custom playback setting reset", 12)
        assert setting(profile, "playback.danmaku") is None
        for key, expected in retained.items():
            assert setting(profile, key) == expected, (key, setting(profile, key))
        assert count(profile, "history") == count(profile, "favorites") == count(profile, "downloads") == 1

        ui(hwnd, "清除播放记录", "invoke")
        ui(hwnd, "清空", "invoke")
        q.wait_for(lambda: count(profile, "history") == 0, "history cleared from storage UI")
        assert count(profile, "favorites") == 1 and count(profile, "downloads") == 1
        ui(hwnd, "清除收藏", "invoke")
        ui(hwnd, "清空", "invoke")
        q.wait_for(lambda: count(profile, "favorites") == 0, "favorites cleared from storage UI")
        assert count(profile, "downloads") == 1
        for key, expected in retained.items():
            assert setting(profile, key) == expected, (key, setting(profile, key))
        print(json.dumps({"reset_preferences": True, "credentials_sources_searches_retained": True,
                          "history_and_favorites_independently_cleared": True, "download_records_retained": True}, ensure_ascii=False))
        q.user.PostMessageW(hwnd, 0x10, 0, 0)
        ui(hwnd, "退出", "invoke")
        assert proc.wait(timeout=12) == 0
    except Exception:
        print(q.log(profile))
        raise
    finally:
        if proc.poll() is None:
            proc.terminate()
            proc.wait(timeout=10)


if __name__ == "__main__":
    executable = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="storage-data-", dir=Path(__file__).parent) as root:
        with q.FixtureServer(("127.0.0.1", 0), q.Fixture) as server:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            try:
                exercise(executable, f"http://127.0.0.1:{server.server_port}", Path(root))
            finally:
                server.shutdown()
