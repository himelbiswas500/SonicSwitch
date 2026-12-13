#!/usr/bin/env python3
"""Fails if any build input contains a non-ASCII byte. Source is kept pure ASCII (\\uXXXX in C#, &#xXXXX; in XAML)
so a compiler or editor that guesses the wrong code page can never garble text (e.g. an ellipsis shown as three odd characters)."""
import pathlib, sys
root = pathlib.Path(__file__).resolve().parent.parent
bad = [str(p.relative_to(root)) for p in root.rglob("*") if p.suffix in {".cs", ".xaml", ".csproj", ".ps1", ".iss", ".yml", ".manifest"} and any(b > 127 for b in p.read_bytes())]
print("non-ASCII build inputs:", bad or "none")
sys.exit(1 if bad else 0)
