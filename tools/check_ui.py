#!/usr/bin/env python3
"""Static UI checks: XAML is well-formed, every handler/binding/resource referenced from XAML exists, no colours outside Theme.xaml."""
import glob, re, sys, pathlib, xml.dom.minidom
root = pathlib.Path(__file__).resolve().parent.parent; S = root / "src"
ok = True
def fail(msg):
    global ok; ok = False; print("FAIL:", msg)
for f in list(S.rglob("*.xaml")): xml.dom.minidom.parse(str(f))
x = (S/"UI/MainWindow.xaml").read_text(encoding="utf-8"); theme = (S/"UI/Theme.xaml").read_text(encoding="utf-8"); brand = (S/"UI/Brand.xaml").read_text(encoding="utf-8")
code = "".join(p.read_text(encoding="utf-8") for p in (S/"UI").glob("*.cs"))
vm = (S/"UI/ViewModels.cs").read_text(encoding="utf-8")
hs = set(re.findall(r'(?:Click|Checked|Handler|KeyDown|LostKeyboardFocus|IsVisibleChanged|PreviewDragOver|ValueChanged)="(\w+)"', x)) - {"True"}
for h in hs:
    if not re.search(r"void\s+" + h + r"\b", code): fail("missing handler " + h)
for n in set(re.findall(r"\{Binding (\w+)", x)):
    if n != "Settings" and not re.search(r"\b" + n + r"\b\s*(\{|=>)", vm): fail("unbound property " + n)
keys = set(re.findall(r'x:Key="(\w+)"', theme + brand + x))
for r in set(re.findall(r"\{StaticResource (\w+)\}", x + theme + brand)):
    if r not in keys: fail("undefined resource " + r)
for f in list(S.rglob("*.cs")) + list(S.rglob("*.xaml")):
    if f.name in ("Theme.xaml", "ThemeColors.cs"): continue
    if re.search(r'"#[0-9A-Fa-f]{6}"|Color\.From(?:Rgb|Argb)', f.read_text(encoding="utf-8")): fail("hard-coded colour in " + f.name)
print("UI checks passed" if ok else "UI checks FAILED"); sys.exit(0 if ok else 1)
