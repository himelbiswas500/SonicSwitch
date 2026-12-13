#!/usr/bin/env python3
"""Fails unless every place that carries the application version agrees."""
import pathlib, re, sys
root = pathlib.Path(__file__).resolve().parent.parent
def read(p): return (root / p).read_text(encoding="utf-8")
csproj = read("src/SonicSwitch.csproj")
def tag(name):
    m = re.search(rf"<{name}>([^<]+)</{name}>", csproj); return m.group(1) if m else None
v = tag("Version")
found = {
    "csproj Version": v, "csproj AssemblyVersion": (tag("AssemblyVersion") or "")[:-2], "csproj FileVersion": (tag("FileVersion") or "")[:-2],
    "csproj InformationalVersion": tag("InformationalVersion"),
    "installer default": (re.search(r'#define MyAppVersion "([^"]+)"', read("installer/SonicSwitch.iss")) or [None, None])[1],
    "app.manifest": (re.search(r'assemblyIdentity version="([\d.]+)"', read("src/app.manifest")) or [None, None])[1],
    "RELEASE_NOTES": (re.search(r"^# SonicSwitch ([\d.]+)", read("RELEASE_NOTES.md"), re.M) or [None, None])[1],
    "CHANGELOG": (re.search(r"^## \[([\d.]+)\]", read("CHANGELOG.md"), re.M) or [None, None])[1],
}
found["app.manifest"] = (found["app.manifest"] or "")[:-2]
bad = {k: x for k, x in found.items() if x != v}
for k, x in found.items(): print(f"{k:28} {x}")
print("versions consistent" if not bad else f"MISMATCH: {bad}")
sys.exit(1 if bad else 0)
