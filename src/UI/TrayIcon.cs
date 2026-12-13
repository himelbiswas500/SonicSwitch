using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Windows;
using WF = System.Windows.Forms;

namespace SonicSwitch.UI;

/// <summary>What the tray menu needs from the application (implemented by App).</summary>
internal interface ITrayHost
{
    void Open();
    void Exit();
    void SetAuto(bool on);
    void SetAutoMic(bool on);
    void PauseAutomation(bool pause);
    (string output, string input, bool auto, bool autoMic) State();
    List<string> Profiles();
    void ApplyProfile(string name);
}

/// <summary>Native NotifyIcon + themed menu. The menu is rebuilt only when it opens, so nothing runs while idle.</summary>
internal sealed class TrayIcon : IDisposable
{
    sealed class MenuColors : WF.ProfessionalColorTable
    {
        static readonly Color Bg = ThemeColors.Drawing("BgSurface"), Sel = ThemeColors.Drawing("BgSelected"), Line = ThemeColors.Drawing("BorderControl");
        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuItemSelected => Sel;
        public override Color MenuItemSelectedGradientBegin => Sel;
        public override Color MenuItemSelectedGradientEnd => Sel;
        public override Color MenuItemBorder => Sel;
        public override Color MenuItemPressedGradientBegin => Sel;
        public override Color MenuItemPressedGradientEnd => Sel;
        public override Color MenuStripGradientBegin => Bg;
        public override Color MenuStripGradientEnd => Bg;
        public override Color ToolStripBorder => Line;
        public override Color MenuBorder => Line;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Line;
        public override Color CheckBackground => ThemeColors.Drawing("AccentBg");
        public override Color CheckSelectedBackground => ThemeColors.Drawing("AccentBg");
        public override Color CheckPressedBackground => ThemeColors.Drawing("AccentBg");
    }

    /// <summary>
    /// Dark flat renderer. It paints the menu background, rows, hover highlight, separators and text itself instead of relying on the
    /// stock drawing, which falls back to the pale-blue system highlight and dark text.
    /// </summary>
    sealed class MenuRenderer : WF.ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        static void Fill(Graphics g, string key, System.Drawing.Rectangle r)
        {
            using var b = new SolidBrush(ThemeColors.Drawing(key));
            g.FillRectangle(b, r);
        }

        protected override void OnRenderToolStripBackground(WF.ToolStripRenderEventArgs e) => Fill(e.Graphics, "BgSurface", e.AffectedBounds);
        protected override void OnRenderImageMargin(WF.ToolStripRenderEventArgs e) => Fill(e.Graphics, "BgSurface", e.AffectedBounds);

        protected override void OnRenderToolStripBorder(WF.ToolStripRenderEventArgs e)
        {
            using var p = new Pen(ThemeColors.Drawing("BorderControl"));
            e.Graphics.DrawRectangle(p, new System.Drawing.Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1));
        }

        protected override void OnRenderMenuItemBackground(WF.ToolStripItemRenderEventArgs e)
        {
            var item = e.Item;
            bool hot = (item.Selected || item.Pressed) && item.Enabled;
            Fill(e.Graphics, hot ? "BgHover" : "BgSurface", new System.Drawing.Rectangle(2, 1, item.Width - 4, item.Height - 2));
        }

        protected override void OnRenderSeparator(WF.ToolStripSeparatorRenderEventArgs e)
        {
            using var p = new Pen(ThemeColors.Drawing("BorderSoft"));
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(p, 6, y, e.Item.Width - 6, y);
        }

        protected override void OnRenderItemText(WF.ToolStripItemTextRenderEventArgs e)
        {
            var color = ThemeColors.Drawing(e.Item.Enabled ? "TextPrimary" : "TextMuted");
            WF.TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, color, e.TextFormat);
        }

        protected override void OnRenderArrow(WF.ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = ThemeColors.Drawing("TextSecondary");
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(WF.ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle; r.Inflate(-1, -1);
            using (var b = new SolidBrush(ThemeColors.Drawing("AccentBg"))) e.Graphics.FillRectangle(b, r);
            var old = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var p = new Pen(ThemeColors.Drawing("Accent"), 2f))
                e.Graphics.DrawLines(p, new[] { new System.Drawing.Point(r.Left + 4, r.Top + r.Height / 2), new System.Drawing.Point(r.Left + r.Width / 2 - 1, r.Bottom - 5), new System.Drawing.Point(r.Right - 4, r.Top + 5) });
            e.Graphics.SmoothingMode = old;
        }
    }

    static readonly MenuRenderer Renderer = new();

    readonly ITrayHost _host;
    readonly WF.NotifyIcon _ni;
    readonly WF.ContextMenuStrip _menu;
    readonly Icon _on, _off;
    bool _lastAuto = true;

    static Icon Load(string file)
    {
        using var s = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/{file}")).Stream;
        return new Icon(s);
    }

    public TrayIcon(ITrayHost host)
    {
        _host = host;
        _on = Load("app.ico"); _off = Load("app_off.ico");
        _menu = new WF.ContextMenuStrip
        {
            BackColor = ThemeColors.Drawing("BgSurface"), ForeColor = ThemeColors.Drawing("TextPrimary"),
            ShowImageMargin = false, ShowCheckMargin = true, Renderer = Renderer,
            Font = new Font("Segoe UI", 10f)
        };
        _menu.Opening += (_, _) => Rebuild();
        _ni = new WF.NotifyIcon { Icon = _on, Text = Branding.AppName, ContextMenuStrip = _menu, Visible = true };
        _ni.MouseUp += (_, e) => { if (e.Button == WF.MouseButtons.Left) host.Open(); };
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "\u2026";

    WF.ToolStripMenuItem Item(string text, Action? click = null, bool enabled = true, bool check = false, bool bold = false)
    {
        var i = new WF.ToolStripMenuItem(text) { Enabled = enabled, Checked = check, Padding = new WF.Padding(2, 5, 2, 5) };
        if (bold) i.Font = new Font("Segoe UI Semibold", 10f);
        if (click != null) i.Click += (_, _) => click();
        return i;
    }

    bool _rebuilding;
    string _builtKey = "";

    /// <summary>
    /// Rebuilds the menu from immutable snapshots, on the UI thread, never re-entrantly, and only when something visible changed.
    /// Never dispose menu items while enumerating _menu.Items: disposing a ToolStripItem removes it from its owner's collection.
    /// Items are therefore snapshotted first and disposed only after they have been removed.
    /// </summary>
    void Rebuild()
    {
        if (_rebuilding) return;                          // Opening can fire again while we are inside: never overlap
        _rebuilding = true;
        try
        {
            // One consistent snapshot of everything the menu shows (the host returns copies of immutable state).
            var state = _host.State(); var profiles = _host.Profiles();
            string key = string.Join("\u001f",
                state.output, state.input, state.auto, state.autoMic,
                string.Join("|", profiles));
            if (key == _builtKey && _menu.Items.Count > 0) return;     // nothing changed since the last build: keep the menu as it is

            var old = _menu.Items.Cast<WF.ToolStripItem>().ToList();    // snapshot BEFORE touching the collection
            _menu.Items.Clear();

            _menu.Items.Add(Item("Open " + Branding.AppName, _host.Open, bold: true));
            _menu.Items.Add(new WF.ToolStripSeparator());
            _menu.Items.Add(Item("Playing on: " + Trim(state.output, 44), enabled: false));
            _menu.Items.Add(Item("Recording from: " + Trim(state.input, 40), enabled: false));
            _menu.Items.Add(new WF.ToolStripSeparator());

            if (profiles.Count > 0)
            {
                var pm = new WF.ToolStripMenuItem("Profiles");
                foreach (var p in profiles) { var pname = p; pm.DropDownItems.Add(Item(Trim(pname, 40), () => _host.ApplyProfile(pname))); }
                _menu.Items.Add(pm);
            }

            bool auto = state.auto, autoMic = state.autoMic;
            _menu.Items.Add(new WF.ToolStripSeparator());
            _menu.Items.Add(Item("Automatic output switching", () => _host.SetAuto(!auto), check: auto));
            _menu.Items.Add(Item("Automatic microphone switching", () => _host.SetAutoMic(!autoMic), check: autoMic));
            bool paused = !auto && !autoMic;
            _menu.Items.Add(Item(paused ? "Resume automation" : "Pause all automation", () => _host.PauseAutomation(!paused)));
            _menu.Items.Add(new WF.ToolStripSeparator());
            _menu.Items.Add(Item("Exit", _host.Exit));
            foreach (var it in _menu.Items.Cast<WF.ToolStripItem>().ToList()) StyleDrop(it);

            foreach (var it in old) it.Dispose();     // safe now: these items are no longer part of the collection being changed
            _builtKey = key;
        }
        finally { _rebuilding = false; }
    }

    static void StyleDrop(WF.ToolStripItem it)
    {
        if (it is WF.ToolStripMenuItem m)
        {
            m.ForeColor = it.Enabled ? ThemeColors.Drawing("TextPrimary") : ThemeColors.Drawing("TextMuted");
            if (m.HasDropDownItems)
            {
                m.DropDown.Renderer = Renderer;
                m.DropDown.BackColor = ThemeColors.Drawing("BgSurface");
                m.DropDown.ForeColor = ThemeColors.Drawing("TextPrimary");
                if (m.DropDown is WF.ToolStripDropDownMenu dm) { dm.ShowImageMargin = false; dm.ShowCheckMargin = true; }
                foreach (WF.ToolStripItem c in m.DropDownItems) StyleDrop(c);
            }
        }
    }

    public void Update(string deviceName, bool auto)
    {
        _ni.Text = Trim($"{Branding.AppName} \u2014 {deviceName}", 63);
        if (auto != _lastAuto) { _ni.Icon = auto ? _on : _off; _lastAuto = auto; }
    }

    public void Notify(string title, string text)
    {
        _ni.BalloonTipTitle = title; _ni.BalloonTipText = text; _ni.BalloonTipIcon = WF.ToolTipIcon.None;
        _ni.ShowBalloonTip(3000);
    }

    public void Dispose() { _ni.Visible = false; _ni.Dispose(); _menu.Dispose(); _on.Dispose(); _off.Dispose(); }
}
