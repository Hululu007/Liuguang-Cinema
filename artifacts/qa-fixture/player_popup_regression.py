from functools import partial
import os
from pathlib import Path
import sys
import tempfile
from threading import Thread

from hdr_desktop_regression import ColorHandler, exercise
from playback_fixture import Server
import window_regression as q


if __name__ == "__main__":
    q.user.SetProcessDpiAwarenessContext(q.c.c_void_p(-4))
    os.environ["TV_TEST_DIRECT_COLOR"] = "1"
    os.environ["TV_TEST_PLAYER_POPUPS"] = "1"
    with tempfile.TemporaryDirectory(prefix="player-popups-", dir=Path(__file__).parent) as profile:
        with Server(("127.0.0.1", 0), partial(ColorHandler, directory=Path(__file__).parent / "apple-color")) as server:
            server.requests = []
            Thread(target=server.serve_forever, daemon=True).start()
            try:
                exercise(Path(sys.argv[1]).resolve(), Path(profile), server)
            finally:
                server.shutdown()
