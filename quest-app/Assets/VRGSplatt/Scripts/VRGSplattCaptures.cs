// VRGSPLATT "Remove old captures" browser. Shared, identical file in both apps (PICO: capture-app,
// Quest: quest-app). Lists <persistentDataPath>/captures/<yyyyMMdd_HHmmss> folders newest first with
// date, SCAN/4D, image count, size and a thumbnail (the middle cam1 image of the capture); the user
// ticks captures with A and deletes them with the trigger after a confirm step. The capture scripts
// only feed it the controller state (HandleInput) and call Tick() each frame while it is open.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;

public class VRGSplattCaptures
{
    class Item
    {
        public string Dir, Name;
        public DateTime When;
        public bool FourD;
        public long Bytes;
        public int Images;
        public string ThumbFile;
        public Texture2D Thumb;
        public bool Loading, Selected;
    }

    const int PerPage = VRGSplattMenu.TilesPerPage, Cols = 4;
    readonly string root;
    readonly VRGSplattMenu menu;
    readonly Action<float> buzz;
    readonly ConcurrentQueue<(Item item, byte[] jpg)> decoded = new ConcurrentQueue<(Item, byte[])>();
    readonly VRGSplattMenu.CaptureTile[] tiles = new VRGSplattMenu.CaptureTile[PerPage];

    List<Item> items;
    volatile List<Item> scanResult;
    volatile bool scanning, deleting;
    volatile string deleteResult;
    int cursor, shownPage = -1, prevX, prevY;
    bool confirm;
    string note;
    float noteUntil;

    public bool IsOpen { get; private set; }

    public VRGSplattCaptures(string capturesRoot, VRGSplattMenu menu, Action<float> buzz)
    {
        root = capturesRoot;
        this.menu = menu;
        this.buzz = buzz;
    }

    public void Open()
    {
        IsOpen = true;
        cursor = 0; confirm = false; note = null; shownPage = -1;
        prevX = prevY = 1; // ignore the stick until it has been released once
        StartScan();
    }

    public void Close()
    {
        IsOpen = false;
        confirm = false;
        if (items != null) foreach (var it in items) DropThumb(it);
        items = null;
    }

    // ------------------------------------------------------------------ input

    /// Edges only (pressed this frame / released this frame). Returns false when the browser should close.
    public bool HandleInput(Vector2 stick, bool aPressed, bool triggerPressed, bool bReleased)
    {
        int sx = Step(stick.x, ref prevX), sy = Step(-stick.y, ref prevY);
        if (deleting) return true;
        if (confirm)
        {
            if (triggerPressed) StartDelete();
            else if (bReleased || aPressed) confirm = false;
            return true;
        }
        if (bReleased) return false;
        if (items == null || items.Count == 0) return true;

        int before = cursor;
        if (sx != 0) cursor = Mathf.Clamp(cursor + sx, 0, items.Count - 1);
        if (sy != 0)
        {
            int c = cursor + sy * Cols;
            if (c >= 0 && c < items.Count) cursor = c;
            else if (sy > 0 && cursor / Cols < (items.Count - 1) / Cols) cursor = items.Count - 1; // short last row
        }
        if (cursor != before) buzz?.Invoke(0.15f);

        if (aPressed)
        {
            items[cursor].Selected = !items[cursor].Selected;
            buzz?.Invoke(0.35f);
        }
        if (triggerPressed)
        {
            if (items.Any(i => i.Selected)) { confirm = true; buzz?.Invoke(0.5f); }
            else Note("Select captures with A/X first");
        }
        return true;
    }

    /// One step per push: fires when the axis passes 0.6, re-arms once it is back inside 0.3.
    static int Step(float v, ref int prev)
    {
        if (Mathf.Abs(v) < 0.3f) { prev = 0; return 0; }
        if (Mathf.Abs(v) < 0.6f || prev != 0) return 0;
        prev = v > 0 ? 1 : -1;
        return prev;
    }

    void Note(string s) { note = s; noteUntil = Time.unscaledTime + 4f; }

    // ------------------------------------------------------------------ per frame

    public void Tick()
    {
        if (!IsOpen) return;
        if (scanResult != null)
        {
            if (items != null) foreach (var it in items) DropThumb(it);
            items = scanResult; scanResult = null; shownPage = -1;
            cursor = Mathf.Clamp(cursor, 0, Math.Max(0, items.Count - 1));
        }
        if (deleteResult != null) { Note(deleteResult); deleteResult = null; }

        int page = cursor / PerPage;
        if (items != null && page != shownPage)
        {
            // keep only this page's thumbnails in memory (each decoded JPEG is several MB)
            for (int i = 0; i < items.Count; i++) if (i / PerPage != page) DropThumb(items[i]);
            shownPage = page;
        }
        LoadThumbs(page);
        Show(page);
    }

    void LoadThumbs(int page)
    {
        if (items == null) return;
        for (int i = page * PerPage; i < Math.Min(items.Count, (page + 1) * PerPage); i++)
        {
            var it = items[i];
            if (it.Thumb != null || it.Loading || it.ThumbFile == null) continue;
            it.Loading = true;
            var file = it.ThumbFile;
            Task.Run(() =>
            {
                byte[] b = null;
                try { b = File.ReadAllBytes(file); } catch { }
                decoded.Enqueue((it, b));
            });
        }
        // decode on the main thread, one per frame to keep the frame time smooth
        if (decoded.TryDequeue(out var d))
        {
            d.item.Loading = false;
            if (d.jpg == null) { d.item.ThumbFile = null; return; }
            if (items == null || !items.Contains(d.item) || items.IndexOf(d.item) / PerPage != shownPage) return;
            var tex = new Texture2D(2, 2, TextureFormat.RGB24, false);
            if (tex.LoadImage(d.jpg, true)) d.item.Thumb = tex;
            else { UnityEngine.Object.Destroy(tex); d.item.ThumbFile = null; }
        }
    }

    static void DropThumb(Item it)
    {
        if (it.Thumb != null) UnityEngine.Object.Destroy(it.Thumb);
        it.Thumb = null;
    }

    void Show(int page)
    {
        string center = null, footer;
        bool warn = false;
        int count = 0, cur = -1;
        if (items == null) center = "READING CAPTURES…";
        else if (deleting) center = "DELETING…";
        else if (items.Count == 0) center = "NO CAPTURES ON THIS HEADSET";

        if (items != null && !deleting)
        {
            int first = page * PerPage;
            count = Math.Min(PerPage, items.Count - first);
            for (int i = 0; i < count; i++)
            {
                var it = items[first + i];
                tiles[i] = new VRGSplattMenu.CaptureTile
                {
                    Thumb = it.Thumb,
                    Line1 = it.When.ToString("ddd d MMM  ·  HH:mm", CultureInfo.InvariantCulture),
                    Line2 = $"{(it.FourD ? "4D" : "SCAN")}  ·  {it.Images} img  ·  {Size(it.Bytes)}",
                    Selected = it.Selected,
                };
            }
            cur = cursor - first;
        }

        var sel = items?.Where(i => i.Selected).ToList() ?? new List<Item>();
        if (confirm)
        {
            warn = true;
            footer = $"DELETE {sel.Count} CAPTURE{(sel.Count == 1 ? "" : "S")} ({Size(sel.Sum(i => i.Bytes))})?  THIS CANNOT BE UNDONE.   TRIGGER = DELETE  ·  B/Y = KEEP";
        }
        else if (note != null && Time.unscaledTime < noteUntil) footer = note;
        else if (items == null || items.Count == 0) footer = "";
        else
        {
            int pages = (items.Count + PerPage - 1) / PerPage;
            footer = (sel.Count > 0 ? $"{sel.Count} SELECTED ({Size(sel.Sum(i => i.Bytes))})   ·   " : "")
                   + $"{items.Count} CAPTURES, {Size(items.Sum(i => i.Bytes))} ON THIS HEADSET"
                   + (pages > 1 ? $"   ·   PAGE {page + 1} / {pages}" : "")
                   + "   ·   COPY TO YOUR PC FIRST";
        }
        menu.ShowCaptures("REMOVE OLD CAPTURES", tiles, count, cur, footer, warn, center);
    }

    static string Size(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        return mb >= 1024 ? (mb / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
             : mb >= 10 ? mb.ToString("0", CultureInfo.InvariantCulture) + " MB"
             : mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
    }

    // ------------------------------------------------------------------ disk (background threads)

    void StartScan()
    {
        if (scanning) return;
        scanning = true;
        Task.Run(() =>
        {
            List<Item> list;
            try { list = Scan(root); }
            catch (Exception e) { Debug.LogWarning("[VRGSplatt] capture scan failed: " + e.Message); list = new List<Item>(); }
            scanResult = list;
            scanning = false;
        });
    }

    static List<Item> Scan(string root)
    {
        var list = new List<Item>();
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.GetDirectories(root))
        {
            var name = Path.GetFileName(dir);
            var it = new Item { Dir = dir, Name = name };
            it.When = name.Length >= 15 && DateTime.TryParseExact(name.Substring(0, 15), "yyyyMMdd_HHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var w) ? w : Directory.GetCreationTime(dir);
            try
            {
                var sj = Path.Combine(dir, "session.json");
                if (File.Exists(sj)) it.FourD = File.ReadAllText(sj).Replace(" ", "").Contains("\"mode\":\"4d\"");
            }
            catch { }
            var jpgs = new List<string>();
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                it.Bytes += f.Length;
                if (f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)) jpgs.Add(f.FullName);
            }
            it.Images = jpgs.Count;
            if (jpgs.Count > 0)
            {
                // middle of the capture: more representative than the first frame, cam1 (left) when there is one
                var pick = jpgs.Where(p => p.EndsWith("_cam1.jpg", StringComparison.OrdinalIgnoreCase)).ToList();
                if (pick.Count == 0) pick = jpgs;
                pick.Sort(StringComparer.Ordinal);
                it.ThumbFile = pick[pick.Count / 2];
            }
            list.Add(it);
        }
        list.Sort((a, b) => b.When.CompareTo(a.When));
        return list;
    }

    void StartDelete()
    {
        var doomed = items.Where(i => i.Selected).ToList();
        confirm = false;
        if (doomed.Count == 0) return;
        deleting = true;
        foreach (var it in doomed) DropThumb(it);
        buzz?.Invoke(0.6f);
        Task.Run(() =>
        {
            int ok = 0; long freed = 0; string err = null;
            foreach (var it in doomed)
            {
                try { Directory.Delete(it.Dir, true); ok++; freed += it.Bytes; }
                catch (Exception e) { err = e.Message; Debug.LogWarning($"[VRGSplatt] could not delete {it.Dir}: {e.Message}"); }
            }
            Debug.Log($"[VRGSplatt] deleted {ok} captures ({freed} bytes)");
            deleteResult = err == null
                ? $"DELETED {ok} CAPTURE{(ok == 1 ? "" : "S")}, FREED {Size(freed)}"
                : $"DELETED {ok} OF {doomed.Count}. ERROR: {err}";
            List<Item> list;
            try { list = Scan(root); } catch { list = new List<Item>(); }
            scanResult = list;
            deleting = false;
        });
    }
}
