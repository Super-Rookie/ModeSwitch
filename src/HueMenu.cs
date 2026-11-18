// HueMenu.cs - the tray menu's "Lights" submenu: brightness, on/off, the room's Hue scenes and each
// light of hue.tv.group with its colours. The state is read in the background when the submenu opens.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

sealed class HueMenu
{
    readonly Func<string> ip, key, groupName;
    readonly Func<string> openSyncApp;        // opens Hue Sync on the TV; null on success, else why not
    readonly Control ui;                      // marshals results back to the UI thread

    // All bridge calls run on one worker thread, in order, so slider moves never overlap.
    readonly BlockingCollection<Action> jobs = new BlockingCollection<Action>();

    // Controls of the submenu currently built (the tray menu is rebuilt every time it opens).
    ToolStripMenuItem root, header, power;
    TrackBar slider;
    Label value;
    readonly List<ToolStripItem> listed = new List<ToolStripItem>();   // scenes and lights, once read
    bool loading;                             // populating the controls: don't send anything back
    string group;                             // the bridge's id for hue.tv.group, once read
    bool anyOn, ready;
    string[] lit = new string[0];             // the lights that are on: the slider changes only these

    public HueMenu(Func<string> ip, Func<string> key, Func<string> groupName, Func<string> openSyncApp, Control ui)
    {
        this.ip = ip; this.key = key; this.groupName = groupName; this.openSyncApp = openSyncApp; this.ui = ui;
        var worker = new Thread(() =>
        {
            foreach (Action job in jobs.GetConsumingEnumerable())
            {
                try { job(); } catch { }
            }
        }) { IsBackground = true, Name = "HueMenu" };
        worker.Start();
    }

    void Run(Action job) { jobs.Add(job); }

    void Ui(Action a)
    {
        try { ui.BeginInvoke(a); } catch { }
    }

    public ToolStripMenuItem Build()
    {
        root = new ToolStripMenuItem("Lights");
        var items = root.DropDownItems;
        listed.Clear();
        group = null;

        header = RoomSoundMenu.Header("Lights: reading...");
        items.Add(header);
        items.Add(RoomSoundMenu.SliderRow(out slider, out value, 1, 100));
        power = new ToolStripMenuItem("On", null, (s, e) =>
        {
            bool on = !anyOn;
            string g = group;
            Run(() => Result(Hue.SetGroup(ip(), key(), g, on), "on/off"));
        });
        items.Add(power);

        string problem = ip().Length == 0 ? "Lights: not configured (hue.ip)"
                       : groupName().Length == 0 ? "Lights: not configured (hue.tv.group)"
                       : key() == null ? "Lights: pair the bridge first (Room setup)"
                       : null;
        SetEnabled(false, problem ?? "Lights: reading...");
        slider.ValueChanged += (s, e) => { value.Text = slider.Value + "%"; if (!loading) QueueBrightness(); };
        ready = problem == null;
        if (ready) root.DropDownOpening += (s, e) => Run(Read);
        return root;
    }

    // For a shortcut: reads what the submenu shows when it opens, then calls done on the UI thread.
    public void Load(Action done)
    {
        if (ready) Run(Read);
        Run(() => Ui(done));
    }

    void SetEnabled(bool on, string status)
    {
        header.Text = status;
        slider.Enabled = power.Enabled = on;
        if (!on) value.Text = "";
    }

    // ---- worker thread ----
    void Read()
    {
        string name = groupName(), g;
        List<HueLight> lights;
        List<KeyValuePair<string, string>> scenes;
        string err = Hue.ReadGroup(ip(), key(), name, out g, out lights, out scenes);
        List<HueSyncArea> areas = null;
        string syncErr = err == null ? Hue.ReadSync(ip(), key(), name, out areas) : null;
        Ui(() =>
        {
            if (header == null) return;
            if (err != null) { SetEnabled(false, "Lights: " + err); return; }
            group = g;
            anyOn = false;
            int bri = 0;
            var on = new List<string>();
            foreach (HueLight l in lights)
            {
                anyOn |= l.On;
                if (l.On && l.Reachable) { bri += l.Brightness; on.Add(l.Id); }
            }
            lit = on.ToArray();
            loading = true;
            slider.Value = lit.Length > 0 ? Math.Max(1, Math.Min(100, (int)Math.Round(bri / (double)lit.Length * 100 / 254))) : 100;
            value.Text = slider.Value + "%";
            loading = false;
            power.Checked = anyOn;
            SetEnabled(true, name);
            if (lit.Length == 0)                      // nothing on: the slider has nothing to change
            {
                slider.Enabled = false;
                value.Text = "";
            }
            ShowLists(lights, scenes, areas, syncErr);
        });
    }

    void ShowLists(List<HueLight> lights, List<KeyValuePair<string, string>> scenes, List<HueSyncArea> areas, string syncErr)
    {
        foreach (ToolStripItem old in listed) root.DropDownItems.Remove(old);
        listed.Clear();
        string g = group;
        Add(SyncMenu(areas, syncErr));
        // The TV room's default: what switching from Theatre to TV puts the lights back to.
        Add(new ToolStripMenuItem("Default", null, (s, e) => Run(() =>
        {
            bool saved;
            string err = Hue.RecallLights(ip(), key(), groupName(), out saved);
            if (err != null) Result(err, "default");
            else if (!saved) Result("none saved yet (Save as default)", "default");
            else Read();
        })) { ToolTipText = "The lights as they were saved for the TV room" });
        Add(new ToolStripMenuItem("Save as default", null, (s, e) => Run(() =>
        {
            string err = Hue.SaveLights(ip(), key(), groupName());
            if (err != null) Result(err, "save default");
            else Ui(() => { if (header != null) header.Text = "Lights: saved as the TV room's default"; });
        })) { ToolTipText = "The lights as they are now become the TV room's default" });
        if (scenes.Count > 0)
        {
            var sceneMenu = new ToolStripMenuItem("Scenes");
            foreach (var scene in scenes)
            {
                string id = scene.Key;
                sceneMenu.DropDownItems.Add(new ToolStripMenuItem(scene.Value, null, (s, e) => Run(() => Result(Hue.RecallScene(ip(), key(), g, id), "scene"))));
            }
            Add(sceneMenu);
        }
        if (lights.Count > 0)
        {
            Add(RoomSoundMenu.Header("Lights:"));
            foreach (HueLight light in lights) Add(LightMenu(light));
        }
    }

    // "TV sync": whether an entertainment area of this room is syncing, opening the TV's Hue Sync app
    // (starting a sync is only possible in that app), and stopping a sync.
    ToolStripMenuItem SyncMenu(List<HueSyncArea> areas, string err)
    {
        var shown = new List<HueSyncArea>();
        if (areas != null)
        {
            foreach (HueSyncArea a in areas) if (a.InRoom) shown.Add(a);
            if (shown.Count == 0) shown.AddRange(areas);      // none shares this room's lights: show them all
        }
        bool syncing = shown.Exists(a => a.Active);
        var item = new ToolStripMenuItem(err != null ? "TV sync: ?" : syncing ? "TV sync: on" : "TV sync: off") { Checked = syncing };
        var sub = item.DropDownItems;
        if (err != null) sub.Add(RoomSoundMenu.Header("Sync: " + err));
        else if (shown.Count == 0) sub.Add(RoomSoundMenu.Header("No entertainment area on the bridge (set one up in the Hue app)"));
        else
            foreach (HueSyncArea a in shown)
                sub.Add(RoomSoundMenu.Header(a.Name + ": " + (a.Active ? "syncing" + (a.Owner != null ? " (" + a.Owner + ")" : "") : "not syncing")));
        sub.Add(new ToolStripSeparator());
        sub.Add(new ToolStripMenuItem("Open Hue Sync on the TV", null, (s, e) => Run(() => Result(openSyncApp(), "open Hue Sync"))));
        foreach (HueSyncArea a in shown)
        {
            if (!a.Active) continue;
            string id = a.Id, name = a.Name;
            sub.Add(new ToolStripMenuItem(shown.Count > 1 ? "Stop sync: " + name : "Stop sync", null, (s, e) => Run(() =>
            {
                string e2 = Hue.StopSync(ip(), key(), id);
                if (e2 != null) Result(e2, "stop sync"); else Read();
            })));
        }
        // The tick: stops a sync that's running, or opens the TV app to start one.
        if (err == null)
        {
            var active = shown.FindAll(a => a.Active).ConvertAll(a => a.Id);
            OnTickClick(item, () => Run(() =>
            {
                if (active.Count == 0) { Result(openSyncApp(), "open Hue Sync"); return; }
                string e2 = null;
                foreach (string id in active) e2 = Hue.StopSync(ip(), key(), id) ?? e2;
                if (e2 != null) Result(e2, "stop sync"); else Read();
            }));
        }
        return item;
    }

    // Clicking the tick of an item that has its own submenu toggles it, as on a plain item. (The
    // tick sits in the item's left margin, about as wide as the item is tall.)
    static void OnTickClick(ToolStripMenuItem item, Action toggle)
    {
        item.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left && e.X < item.Height + 2) toggle(); };
    }

    // One light's own submenu: on/off, and whichever colours the light can show.
    ToolStripMenuItem LightMenu(HueLight l)
    {
        var item = new ToolStripMenuItem(l.Reachable ? l.Name : l.Name + " (no power)") { Checked = l.On, Enabled = l.Reachable };
        var sub = item.DropDownItems;
        Action toggle = () =>
        {
            bool on = !item.Checked;
            Run(() =>
            {
                string err = Hue.SetLight(ip(), key(), l.Id, on);
                if (err != null) Result(err, l.Name); else Read();   // re-read: the slider and "On" follow which lights are lit
            });
        };
        sub.Add(new ToolStripMenuItem("On", null, (s, e) => toggle()) { Checked = l.On });
        if (l.Reachable) OnTickClick(item, toggle);
        if (l.HasColour)
            sub.Add(new ToolStripMenuItem("Colour...", null, (s, e) => Ui(() => PickColour(l))));
        if (l.HasWhite)
            for (int i = 0; i < Whites.GetLength(0); i++)
            {
                int mired = (int)Whites[i, 1];
                sub.Add(new ToolStripMenuItem((string)Whites[i, 0], null, (s, e) => Run(() => Result(Hue.SetLightWhite(ip(), key(), l.Id, mired), l.Name))));
            }
        if (!l.HasColour && !l.HasWhite)
            sub.Add(RoomSoundMenu.Header("No colour on this light"));
        return item;
    }

    static readonly object[,] Whites = { { "Warm white", 370 }, { "Neutral white", 250 }, { "Cool white", 153 } };

    void PickColour(HueLight l)
    {
        int r, g, b;
        Hue.XyToRgb(l.X, l.Y, out r, out g, out b);
        using (var dialog = new ColorDialog { FullOpen = true, Color = Color.FromArgb(r, g, b) })
        using (var owner = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, FormBorderStyle = FormBorderStyle.None, Size = new Size(1, 1) })
        {
            owner.Show();                             // a tray app has no window, so the dialog needs one to stay in front
            if (dialog.ShowDialog(owner) != DialogResult.OK) return;
            Color c = dialog.Color;
            Run(() => Result(Hue.SetLightColour(ip(), key(), l.Id, c.R, c.G, c.B), l.Name));
        }
    }

    void Add(ToolStripItem item)
    {
        listed.Add(item);
        root.DropDownItems.Add(item);
    }

    void Result(string err, string what)
    {
        if (err == null) return;
        string msg = "Lights: " + what + " failed - " + err;
        Ui(() => { if (header != null) header.Text = msg; });
    }

    // Slider moves are coalesced: only the latest position is sent once the worker gets to it. The
    // pause keeps to the rate of commands the bridge can pass on to the lights.
    volatile bool queued;
    volatile int wanted;

    void QueueBrightness()
    {
        wanted = slider.Value;
        if (queued) return;
        queued = true;
        string[] lights = lit;
        Run(() =>
        {
            queued = false;
            int percent = wanted;
            foreach (string light in lights) Result(Hue.SetLightBrightness(ip(), key(), light, percent), "brightness");
            Thread.Sleep(250);
        });
    }
}
