#!/usr/bin/env python3
"""Checks WCAG contrast ratios of the colour pairs the UI actually uses (reads src/UI/Theme.xaml)."""
import re, sys, pathlib
root = pathlib.Path(__file__).resolve().parent.parent
tok = {m.group(1): m.group(2) for m in re.finditer(r'<Color x:Key="(\w+)Color">#([0-9A-Fa-f]{6})</Color>', (root/"src/UI/Theme.xaml").read_text())}

def rgb(h): return tuple(int(h[i:i+2], 16) for i in (0, 2, 4))
def lum(c):
    f = lambda v: (v/255)/12.92 if v/255 <= 0.03928 else (((v/255)+0.055)/1.055)**2.4
    r, g, b = map(f, c); return 0.2126*r + 0.7152*g + 0.0722*b
def ratio(a, b):
    la, lb = sorted((lum(a), lum(b)), reverse=True); return (la+0.05)/(lb+0.05)
def blend(fg, bg, a): return tuple(round(f*a + b*(1-a)) for f, b in zip(fg, bg))
C = lambda n: rgb(tok[n])

checks = []   # (label, fg, bg, minimum)
for bg in ["BgApp", "BgSurface", "BgCard", "BgCardHover", "BgCardActive", "BgControl", "BgHover", "BgSelected", "BgTile"]:
    checks += [(f"TextPrimary on {bg}", C("TextPrimary"), C(bg), 7.0), (f"TextSecondary on {bg}", C("TextSecondary"), C(bg), 7.0)]
for bg in ["BgApp", "BgSurface", "BgCard", "BgCardHover", "BgCardActive", "BgControl"]:
    checks.append((f"TextMuted on {bg}", C("TextMuted"), C(bg), 4.5))
# unavailable (disconnected) cards are drawn at 80 % opacity over the card background
for bg in ["BgCard", "BgCardHover"]:
    for t, m in [("TextPrimary", 7.0), ("TextSecondary", 4.5), ("TextMuted", 4.5)]:
        checks.append((f"{t} @80% on {bg} (disconnected card)", blend(C(t), C(bg), 0.8), C(bg), m))
checks += [
    ("TextDisabled on BgCard (disabled text)", C("TextDisabled"), C("BgCard"), 3.0),
    ("AccentText on AccentBg (DEFAULT chip)", C("AccentText"), C("AccentBg"), 7.0),
    ("SuccessText on SuccessBg (PREFERRED chip)", C("SuccessText"), C("SuccessBg"), 7.0),
    ("WarnText on WarnBg (warning banner)", C("WarnText"), C("WarnBg"), 7.0),
    ("ErrorText on ErrorBg", C("ErrorText"), C("ErrorBg"), 7.0),
    ("TextSecondary on BgTile (chip text)", C("TextSecondary"), C("BgTile"), 7.0),
    ("TextPrimary on BgTooltip", C("TextPrimary"), C("BgTooltip"), 7.0),
    ("Primary button text (BgApp) on AccentStrong", C("BgApp"), C("AccentStrong"), 4.5),
    ("Primary button text (BgApp) on Accent (hover)", C("BgApp"), C("Accent"), 4.5),
    ("TextPrimary on BgSunken (footer)", C("TextPrimary"), C("BgSunken"), 7.0),
    ("TextMuted on BgSunken (footer)", C("TextMuted"), C("BgSunken"), 4.5),
    ("TextOnAccent on Danger (close hover)", C("TextOnAccent"), C("Danger"), 4.5),
    ("TextPrimary on AccentBg (icon tile)", C("TextPrimary"), C("AccentBg"), 7.0),
    ("Accent underline/focus on BgApp", C("Accent"), C("BgApp"), 3.0),
    # non-text UI components (WCAG 1.4.11: 3:1)
    ("BorderControl on BgCard (button/chip outline)", C("BorderControl"), C("BgCard"), 3.0),
    ("BorderControl on BgApp", C("BorderControl"), C("BgApp"), 3.0),
    ("Accent focus ring on BgCard", C("Accent"), C("BgCard"), 3.0),
    ("Switch track off vs BgCard (with outline)", C("BorderControl"), C("BgCard"), 3.0),
    ("AccentStrong (switch on) on BgCard", C("AccentStrong"), C("BgCard"), 3.0),
    ("Knob on SwitchOff", C("Knob"), C("SwitchOff"), 3.0),
    ("Slider thumb white on SliderTrack", C("TextOnAccent"), C("SliderTrack"), 3.0),
    ("ScrollThumb on BgApp", C("ScrollThumb"), C("BgApp"), 3.0),
    ("Status dot Success on BgCard", C("Success"), C("BgCard"), 3.0),
]
bad = 0
print(f"{'pair':58} {'ratio':>6} {'min':>5}  result")
for label, fg, bg, mn in checks:
    r = ratio(fg, bg); ok = r >= mn; bad += not ok
    print(f"{label:58} {r:6.2f} {mn:5.1f}  {'PASS' if ok else 'FAIL'}")
print(f"\n{len(checks)-bad}/{len(checks)} pairs pass")
sys.exit(1 if bad else 0)
