#!/usr/bin/env python3
"""Builds a release zip + manifest.json for a Jellyfin plugin repository.

Usage: tools/package.py <path to built Jellyfin.Plugin.PublicTv.dll> <source URL of the zip> [out dir]
The source URL is where you will publish the zip (e.g. a GitHub release asset).
"""
import datetime, hashlib, json, os, re, sys, zipfile

dll, url = sys.argv[1], sys.argv[2]
out = sys.argv[3] if len(sys.argv) > 3 else "dist"
here = os.path.dirname(os.path.abspath(__file__))
meta = {}
changelog, in_changelog = [], False
for line in open(os.path.join(here, "..", "build.yaml"), encoding="utf-8"):
    if in_changelog and line.startswith("  "):
        changelog.append(line.strip())
        continue
    in_changelog = False
    if ":" in line and not line.startswith((" ", "-")):
        k, v = line.split(":", 1)
        meta[k.strip()] = v.strip().strip('"')
        in_changelog = k.strip() == "changelog"
# Only the entry of the current version ("<version>: text" blocks).
entries = dict(e.split(": ", 1) for e in re.split(r"\s(?=\d+\.\d+\.\d+\.\d+: )", " ".join(changelog)) if ": " in e)
entry = entries.get(meta["version"], "First release.")
os.makedirs(out, exist_ok=True)
zname = os.path.join(out, "publictv_%s.zip" % meta["version"])
with zipfile.ZipFile(zname, "w", zipfile.ZIP_DEFLATED) as z:
    z.write(dll, os.path.basename(dll))
md5 = hashlib.md5(open(zname, "rb").read()).hexdigest()
manifest = [{
    "guid": meta["guid"], "name": meta["name"], "overview": meta["overview"],
    "description": "Free-to-air public TV channels and your own sources (M3U, Xtream Codes API, TVHeadend).",
    "owner": meta["owner"], "category": meta["category"],
    "versions": [{"version": meta["version"], "changelog": entry, "targetAbi": meta["targetAbi"],
                  "sourceUrl": url, "checksum": md5,
                  "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")}]}]
json.dump(manifest, open(os.path.join(out, "manifest.json"), "w"), indent=2)
print(zname, md5)
