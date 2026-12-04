#!/usr/bin/env python3
"""Mock sources for local tests of the Public TV plugin (no real provider needed).

Serves, with the dummy credentials demo/demo:
  M3U (HTTP Basic):   /m3u/list.m3u   + XMLTV /m3u/epg.xml
  M3U, mostly broken: /m3u/broken.m3u (1 working, 3x HTTP 404, 1x HTTP 410, 1x HTTP 503) – tests the immediate
                      check after adding a source: 404/410 hidden at once, 503 only after N failures
  Xtream Codes API:   /player_api.php?username=demo&password=demo[&action=get_live_streams|get_live_categories]
                      /live/demo/demo/<id>.ts, /xmltv.php?username=demo&password=demo
  TVHeadend (Basic):  /playlist/channels.m3u, /stream/channelid/<n>, /xmltv/channels
  M3U, large:         /m3u/big.m3u (12000 channels with country prefixes "UK| ", "DE┃ ", "[US] ", "FR: " and
                      group-titles "UK | Sports" …; 10 % without country) – bulk editing / performance tests
  M3U, rules:         /m3u/countries.m3u (6 channels UK/DE/US/none; /control/extra?n=N adds N new UK + N new DE)
  M3U, duplicates:    /m3u/dups.m3u ("Dup Sport" HD/FHD/SD/4K variants – kill "dupmain" to test the automatic
                      replacement; 4K is always dead; "Dup News" twice in different groups; plus 4 separator rows that must be ignored)
Test control:          /control/kill?ch=<name>  /control/revive?ch=<name>  (simulate dead channels)

Media is generated once with ffmpeg (test pattern): MEDIA_DIR/test.ts and MEDIA_DIR/hls/index.m3u8.

Usage: mock_sources.py [--host 127.0.0.1] [--port 18299] [--public-url http://127.0.0.1:18299] [--media DIR]
"""
import argparse, base64, datetime, json, os, subprocess, threading, time
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler
from urllib.parse import urlparse, parse_qs

USER, PASS = "demo", "demo"
DEAD = set()
EXTRA = [0]
BIG_N = 12000
GENRES = ["Entertainment", "Sports", "News", "Movies", "Kids"]
COUNTRIES = [("UK", "UK| ", "UK | "), ("UK", "UK| ", "UK | "), ("UK", "UK| ", "UK | "), ("UK", "UK| ", "UK | "),
             ("DE", "DE┃ ", "DE | "), ("DE", "DE┃ ", "DE | "), ("US", "[US] ", "US | "), ("US", "[US] ", "US | "),
             ("FR", "FR: ", "FR | "), ("", "", "")]
LOCK = threading.Lock()


def make_media(d):
    os.makedirs(os.path.join(d, "hls"), exist_ok=True)
    ts = os.path.join(d, "test.ts")
    if not os.path.exists(ts):
        subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=25",
                        "-f", "lavfi", "-i", "sine=frequency=440", "-t", "120", "-c:v", "libx264", "-preset", "veryfast", "-g", "50",
                        "-c:a", "aac", "-f", "mpegts", ts], check=True)
    pl = os.path.join(d, "hls", "index.m3u8")
    if not os.path.exists(pl):
        subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-y", "-i", ts, "-c", "copy", "-f", "hls", "-hls_time", "4",
                        "-hls_list_size", "0", "-hls_segment_filename", os.path.join(d, "hls", "seg%03d.ts"), pl], check=True)


def xmltv(channels):
    now = datetime.datetime.now(datetime.timezone.utc).replace(minute=0, second=0, microsecond=0)
    out = ['<?xml version="1.0" encoding="UTF-8"?>', '<tv generator-info-name="mock">']
    for cid, name in channels:
        out.append(f'<channel id="{cid}"><display-name>{name}</display-name></channel>')
    for cid, name in channels:
        for h in range(-2, 24):
            s = now + datetime.timedelta(hours=h)
            e = s + datetime.timedelta(hours=1)
            f = lambda t: t.strftime("%Y%m%d%H%M%S +0000")
            out.append(f'<programme start="{f(s)}" stop="{f(e)}" channel="{cid}"><title lang="en">{name} show {h + 2}</title>'
                       f'<desc lang="en">Mock programme for {name}.</desc></programme>')
    out.append("</tv>")
    return "\n".join(out).encode()


class H(BaseHTTPRequestHandler):
    server_version = "mock"

    def log_message(self, fmt, *args):  # keep test logs short, never echo query strings
        print("%s %s" % (self.command, urlparse(self.path).path), flush=True)

    def basic_ok(self):
        h = self.headers.get("Authorization", "")
        if h.startswith("Basic ") and base64.b64decode(h[6:]).decode() == f"{USER}:{PASS}":
            return True
        self.send_response(401)
        self.send_header("WWW-Authenticate", 'Basic realm="mock"')
        self.send_header("Content-Length", "0")
        self.end_headers()
        return False

    def send(self, body, ctype, code=200):
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def file(self, path, ctype):
        if not os.path.exists(path):
            return self.send(b"not found", "text/plain", 404)
        with open(path, "rb") as fh:
            self.send(fh.read(), ctype)

    def media(self, name):
        with LOCK:
            dead = name in DEAD
        if dead:
            return self.send(b"gone", "text/plain", 404)
        return self.live_ts(os.path.join(self.server.media, "test.ts"))

    def live_ts(self, path):
        """Emulates a live MPEG-TS stream: endless loop, paced at the file's real-time rate."""
        size = os.path.getsize(path)
        rate = size / 120.0  # test.ts is 120 s long
        self.send_response(200)
        self.send_header("Content-Type", "video/mp2t")
        self.send_header("Connection", "close")
        self.end_headers()
        chunk = 188 * 348
        start, sent = time.monotonic(), 0
        try:
            while True:
                with open(path, "rb") as fh:
                    while True:
                        data = fh.read(chunk)
                        if not data:
                            break
                        self.wfile.write(data)
                        sent += len(data)
                        ahead = sent / rate - (time.monotonic() - start)
                        if ahead > 2:  # keep at most ~2 s buffer ahead of real time
                            time.sleep(ahead - 2)
        except (BrokenPipeError, ConnectionResetError):
            return

    def do_GET(self):
        u = urlparse(self.path)
        q = {k: v[0] for k, v in parse_qs(u.query).items()}
        base = self.server.public_url
        p = u.path
        if p == "/control/extra":
            EXTRA[0] = int(q.get("n", "0"))
            return self.send(json.dumps({"extra": EXTRA[0]}).encode(), "application/json")
        if p.startswith("/control/"):
            with LOCK:
                (DEAD.add if p.endswith("kill") else DEAD.discard)(q.get("ch", ""))
                return self.send(json.dumps(sorted(DEAD)).encode(), "application/json")
        # --- M3U with HTTP Basic auth
        if p.startswith("/m3u/"):
            if not self.basic_ok():
                return
            if p == "/m3u/list.m3u":
                body = (f'#EXTM3U url-tvg="{base}/m3u/epg.xml"\n'
                        f'#EXTINF:-1 tvg-id="test.one" tvg-logo="{base}/logo.png" group-title="Mock",Test Pattern One\n{base}/m3u/media/one.ts\n'
                        f'#EXTINF:-1 tvg-id="DasErste.de" group-title="Mock",Das Erste HD\n{base}/m3u/media/erste.ts\n'
                        f'#EXTINF:-1 tvg-id="test.hls" group-title="Mock",Test HLS\n{base}/m3u/hls/index.m3u8\n'
                        f'#EXTINF:-1 tvg-id="test.dead" group-title="Mock",Dead Channel\n{base}/m3u/media/missing.ts\n')
                return self.send(body.encode(), "audio/x-mpegurl")
            if p == "/m3u/big.m3u":
                out = ["#EXTM3U"]
                for i in range(BIG_N):
                    _, prefix, grp = COUNTRIES[i % 10]
                    genre = GENRES[(i // 10) % len(GENRES)]
                    out.append(f'#EXTINF:-1 tvg-id="big.{i}" group-title="{grp + genre if grp else "Music"}",{prefix}{genre} {i:05d}')
                    out.append(f"{base}/m3u/fast/{i}.ts")
                return self.send(("\n".join(out) + "\n").encode(), "audio/x-mpegurl")
            if p == "/m3u/countries.m3u":
                items = [("UK| Rule One", "UK | Sports"), ("UK| Rule Two", "UK | News"), ("DE┃ Regel Eins", "DE | Sport"),
                         ("DE┃ Regel Zwei", "DE | Nachrichten"), ("[US] Rule Three", "US | News"), ("Plain Rule Four", "Music")]
                for k in range(1, EXTRA[0] + 1):
                    items += [(f"UK| Extra {k}", "UK | Sports"), (f"DE┃ Extra {k}", "DE | Sport")]
                body = "#EXTM3U\n" + "".join(f'#EXTINF:-1 tvg-id="cty.{n2}" group-title="{g}",{n2}\n{base}/m3u/fast/c{j}.ts\n' for j, (n2, g) in enumerate(items))
                return self.send(body.encode(), "audio/x-mpegurl")
            if p.startswith("/m3u/fast/"):
                # Small, quick MPEG-TS answer (first 75 KB of the test stream) so thousands of checks stay cheap.
                with open(os.path.join(self.server.media, "test.ts"), "rb") as fh:
                    return self.send(fh.read(188 * 400), "video/mp2t")
            if p == "/m3u/dups.m3u":
                body = ("#EXTM3U\n"
                        f'#EXTINF:-1 tvg-id="dup.hd" group-title="UK | Sports",UK| Dup Sport HD\n{base}/m3u/media/dupmain.ts\n'
                        f'#EXTINF:-1 tvg-id="dup.fhd" group-title="UK | Sports",UK| Dup Sport FHD\n{base}/m3u/media/dupfhd.ts\n'
                        f'#EXTINF:-1 tvg-id="dup.sd" group-title="UK | Sports",UK| Dup Sport SD\n{base}/m3u/media/dupsd.ts\n'
                        f'#EXTINF:-1 tvg-id="dup.4k" group-title="UK | Sports",UK| Dup Sport 4K\n{base}/m3u/media/missing.ts?n=4k\n'
                        f'#EXTINF:-1 tvg-id="dupn.1" group-title="DE | News",DE┃ Dup News\n{base}/m3u/media/dupnews1.ts\n'
                        f'#EXTINF:-1 tvg-id="dupn.2" group-title="DE | Info",DE┃ Dup News\n{base}/m3u/media/dupnews2.ts\n'
                        f'#EXTINF:-1 tvg-id="dupx.1" group-title="AR | General",AR┃ Single Arabic\n{base}/m3u/media/duparab.ts\n'
                        f'#EXTINF:-1 tvg-id="dupx.2" group-title="PPV",EN┃ Box Office FHD\n{base}/m3u/media/dupen.ts\n'
                        f'#EXTINF:-1 group-title="UK | Sports",☰☰☰☰ UK┃ MOTOR SPORTS ☰☰☰☰\n{base}/m3u/media/sep1.ts\n'
                        f'#EXTINF:-1 group-title="DE | News",##### DE #####\n{base}/m3u/media/sep2.ts\n'
                        f'#EXTINF:-1 group-title="UK | Sports",----- SPORT -----\n{base}/m3u/media/sep3.ts\n'
                        f'#EXTINF:-1 group-title="PPV",★★★ HIGHLIGHTS ★★★\n{base}/m3u/media/sep4.ts\n')
                return self.send(body.encode(), "audio/x-mpegurl")
            if p == "/m3u/broken.m3u":
                body = (f'#EXTM3U\n'
                        f'#EXTINF:-1 tvg-id="brk.ok" group-title="Broken",Broken Source Working\n{base}/m3u/media/brkok.ts\n'
                        f'#EXTINF:-1 tvg-id="brk.a" group-title="Broken",Gone Alpha\n{base}/m3u/media/missing.ts?n=a\n'
                        f'#EXTINF:-1 tvg-id="brk.b" group-title="Broken",Gone Bravo\n{base}/m3u/media/missing.ts?n=b\n'
                        f'#EXTINF:-1 tvg-id="brk.c" group-title="Broken",Gone Charlie\n{base}/m3u/media/missing.ts?n=c\n'
                        f'#EXTINF:-1 tvg-id="brk.410" group-title="Broken",Gone Delta 410\n{base}/m3u/media/gone410.ts\n'
                        f'#EXTINF:-1 tvg-id="brk.503" group-title="Broken",Flaky Echo 503\n{base}/m3u/media/err503.ts\n')
                return self.send(body.encode(), "audio/x-mpegurl")
            if p == "/m3u/epg.xml":
                return self.send(xmltv([("test.one", "Test Pattern One"), ("test.hls", "Test HLS")]), "application/xml")
            if p.startswith("/m3u/media/"):
                n = p.rsplit("/", 1)[1][:-3]
                if n == "missing":
                    return self.send(b"gone", "text/plain", 404)
                if n == "gone410":
                    return self.send(b"gone", "text/plain", 410)
                if n == "err503":
                    return self.send(b"busy", "text/plain", 503)
                return self.media(n)
            if p.startswith("/m3u/hls/"):
                with LOCK:
                    if "hls" in DEAD:
                        return self.send(b"gone", "text/plain", 404)
                f = p.rsplit("/", 1)[1]
                return self.file(os.path.join(self.server.media, "hls", f), "application/vnd.apple.mpegurl" if f.endswith(".m3u8") else "video/mp2t")
        # --- Xtream Codes API (credentials in query/path)
        if p == "/player_api.php" or p == "/xmltv.php":
            if q.get("username") != USER or q.get("password") != PASS:
                return self.send(json.dumps({"user_info": {"auth": 0}}).encode(), "application/json")
            if p == "/xmltv.php":
                return self.send(xmltv([("xt.test", "Xtream Test")]), "application/xml")
            a = q.get("action")
            if a == "get_live_categories":
                return self.send(json.dumps([{"category_id": "1", "category_name": "Mock"}]).encode(), "application/json")
            if a == "get_live_streams":
                return self.send(json.dumps([
                    {"num": 1, "name": "Xtream Test", "stream_id": 101, "stream_icon": "", "epg_channel_id": "xt.test", "category_id": "1"},
                    {"num": 2, "name": "ZDF HD", "stream_id": 102, "stream_icon": "", "epg_channel_id": "ZDF.de", "category_id": "1"},
                    {"num": 3, "name": "Xtream Dead", "stream_id": 103, "stream_icon": "", "epg_channel_id": "", "category_id": "1"}]).encode(), "application/json")
            return self.send(json.dumps({"user_info": {"auth": 1}}).encode(), "application/json")
        if p.startswith("/live/"):
            parts = p.split("/")
            if len(parts) != 5 or parts[2] != USER or parts[3] != PASS:
                return self.send(b"forbidden", "text/plain", 403)
            sid = parts[4].split(".")[0]
            return self.send(b"gone", "text/plain", 404) if sid == "103" else self.media("xt" + sid)
        # --- TVHeadend (HTTP Basic auth)
        if p in ("/playlist/channels.m3u", "/xmltv/channels") or p.startswith("/stream/channelid/"):
            if not self.basic_ok():
                return
            if p == "/playlist/channels.m3u":
                body = (f"#EXTM3U\n#EXTINF:-1 tvg-id=\"tvh1\",TVH Test One\n{base}/stream/channelid/1?profile=pass\n"
                        f"#EXTINF:-1 tvg-id=\"tvh2\",TVH Test Two\n{base}/stream/channelid/2?profile=pass\n")
                return self.send(body.encode(), "audio/x-mpegurl")
            if p == "/xmltv/channels":
                return self.send(xmltv([("tvh1", "TVH Test One"), ("tvh2", "TVH Test Two")]), "application/xml")
            return self.media("tvh" + p.rsplit("/", 1)[1])
        if p == "/logo.png":
            return self.send(base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="), "image/png")
        self.send(b"not found", "text/plain", 404)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=18299)
    ap.add_argument("--public-url", default=None)
    ap.add_argument("--media", default=os.path.join(os.getcwd(), "mock-media"))
    a = ap.parse_args()
    make_media(a.media)
    srv = ThreadingHTTPServer((a.host, a.port), H)
    srv.media = a.media
    srv.public_url = a.public_url or f"http://{a.host}:{a.port}"
    print(f"mock sources on {srv.public_url}", flush=True)
    srv.serve_forever()


if __name__ == "__main__":
    main()
